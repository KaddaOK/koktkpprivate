using System;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using PuppeteerSharp;

public interface IKarafunAutomator
{
    Task MonitorKarafunWebPlayer(IPage page, CancellationToken cancellationToken);
    Task<StatusCheckResult<KarafunStatus>> CheckStatus(IPage page);
    Task Seek(IPage page, long positionMs);
    event PlaybackProgressEventHandler PlaybackProgress;
    event PlaybackDurationChangedEventHandler PlaybackDurationChanged;
}

public enum KarafunStatus
{
    NotStarted,
    Checking,
    NotLoggedIn,
    Active,
    Inactive,
    Unknown,
    FatalError
}

public class KarafunAutomator : WebAutomatorBase<KarafunStatus>, IKarafunAutomator
{
    public string CurrentPath { get; private set; }
    public long? CurrentPositionMs { get; private set; }
    public long? ItemDurationMs { get; private set; }

    public async Task Seek(IPage page, long positionMs)
    {
        if (page == null || ItemDurationMs == null || ItemDurationMs <= 0)
        {
            return;
        }

        if (positionMs < 0)
        {
            positionMs = 0;
        }
        else if (positionMs > ItemDurationMs)
        {
            return;
        }

        var fraction = (double)positionMs / ItemDurationMs.Value;

        // The player page has TWO <input type="range"> controls — the seek
        // scrubber and the volume control — and neither has a semantic class or
        // id. SeekScrubberScript tells them apart structurally (see its doc
        // comment), locates the seek bar, and either returns its box for a
        // trusted click at the proportional position or sets its value directly
        // when it has no clickable box. Doing the lookup AND the seek in ONE
        // evaluation removes the re-query race and makes it impossible to land
        // on the volume control.
        try
        {
            var result = await page.EvaluateFunctionAsync<double[]>(SeekScrubberScript, fraction);
            if (result == null || result.Length == 0)
            {
                GD.PrintErr("Karafun seek: seek scrubber not found — it only exists while a song is playing.");
                return;
            }

            if (result[1] > 0) // clickable box available
            {
                var clickX = (decimal)(result[2] + result[4] * fraction);
                var clickY = (decimal)(result[3] + result[5] / 2);
                await page.Mouse.ClickAsync(clickX, clickY);
            }
            else
            {
                GD.Print("Karafun seek: scrubber had no clickable box; value set programmatically.");
            }
        }
        catch (Exception ex)
        {
            GD.PrintErr($"Karafun seek failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Finds the seek scrubber and seeks it to <c>fraction</c> of its range,
    /// all in ONE evaluation. Returns <c>null</c> when the scrubber is not on
    /// the page (it only exists while a song is playing); otherwise returns
    /// <c>[1, clickable, x, y, width, height]</c>. When <c>clickable</c> is 1
    /// the caller performs a trusted click at the proportional position; when
    /// it is 0 the script has already set the value itself.
    ///
    /// The player has TWO <c>input[type="range"]</c> controls — the seek bar
    /// and the volume control — and neither has a semantic class or id. They
    /// are told apart structurally: the seek bar sits in the transport strip,
    /// whose ancestor chain contains BOTH <c>tabular-nums</c> time labels
    /// (elapsed + remaining); the volume control lives in the top bar, nowhere
    /// near those labels. For every range input we walk up its ancestors and
    /// record the first one holding at least two time labels; the input whose
    /// such ancestor is CLOSEST (fewest hops) is the seek bar. Stray
    /// <c>tabular-nums</c> elsewhere on the page are ignored, and the volume
    /// control can never be selected.
    ///
    /// Fallback (no clickable box): set the value via the native setter and
    /// fire input/change events so framework-controlled sliders pick it up.
    /// </summary>
    private const string SeekScrubberScript = @"(fraction) => {
        const times = Array.from(document.querySelectorAll('.tabular-nums'));
        if (times.length < 2) return null;
        let best = null;
        let bestHops = Infinity;
        const inputs = Array.from(document.querySelectorAll('input[type=""range""]'));
        for (const input of inputs) {
            let el = input;
            let hops = 0;
            while (el && el.parentElement) {
                let count = 0;
                for (const t of times) {
                    if (el.contains(t)) count++;
                }
                if (count >= 2) {
                    if (hops < bestHops) { best = input; bestHops = hops; }
                    break;
                }
                el = el.parentElement;
                hops++;
            }
        }
        if (!best) return null;
        const r = best.getBoundingClientRect();
        if (r.width > 0) {
            return [1, 1, r.x, r.y, r.width, r.height];
        }
        const min = parseFloat(best.min) || 0;
        const max = parseFloat(best.max) || 100;
        const value = min + (max - min) * fraction;
        const nativeSetter = Object.getOwnPropertyDescriptor(
            window.HTMLInputElement.prototype, 'value').set;
        nativeSetter.call(best, value);
        best.dispatchEvent(new Event('input', { bubbles: true }));
        best.dispatchEvent(new Event('change', { bubbles: true }));
        return [1, 0, 0, 0, 0, 0];
    }";

    public event PlaybackProgressEventHandler PlaybackProgress;
    public event PlaybackDurationChangedEventHandler PlaybackDurationChanged;

    /// <summary>
    /// Continuously monitor the Karafun web player for playback progress updates.
    /// This is designed to run in the background and only emit events when something is playing.
    /// </summary>
    public async Task MonitorKarafunWebPlayer(IPage page, CancellationToken cancellationToken)
    {
        GD.Print("Starting Karafun web player monitoring...");
        
        // Wait for the player time elements to be present
        var playerTimeSelector = ".select-none.tabular-nums";
        try
        {
            await page.WaitForSelectorAsync(playerTimeSelector, new WaitForSelectorOptions { Visible = true, Timeout = 30000 });
            GD.Print("Karafun player time elements found, monitoring started.");
        }
        catch (Exception ex)
        {
            GD.PrintErr($"Could not find Karafun player time elements: {ex.Message}");
            return;
        }

        var previousElapsedTime = "";
        var wasPlaying = false;
        
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var timeElements = await page.QuerySelectorAllAsync(playerTimeSelector);
                if (timeElements == null || timeElements.Length < 2)
                {
                    await Task.Delay(1000, cancellationToken).ContinueWith(task => { });
                    continue;
                }

                var time1Text = await GetInnerTextContent(page, timeElements[0]);
                var time2Text = await GetInnerTextContent(page, timeElements[1]);

                // Normalize Unicode minus sign (U+2212) to regular hyphen-minus
                if (time1Text != null)
                {
                    time1Text = time1Text.Replace('−', '-');
                }
                if (time2Text != null)
                {
                    time2Text = time2Text.Replace('−', '-');
                }

                // Check if something is playing (not both 0:00)
                var isPlaying = !((time1Text == "0:00" || time1Text == "-0:00") && 
                                  (time2Text == "0:00" || time2Text == "-0:00"));

                if (isPlaying)
                {
                    if (!wasPlaying)
                    {
                        GD.Print("Karafun playback detected.");
                        wasPlaying = true;
                        ItemDurationMs = 0; // Reset duration for new song
                    }

                    string elapsedTimeText = null;
                    string totalOrRemainingTimeText = null;

                    // Determine which is elapsed and which is remaining/total
                    if (time1Text != null && time1Text.StartsWith("-"))
                    {
                        elapsedTimeText = time2Text;
                        totalOrRemainingTimeText = time1Text.Substring(1);
                    }
                    else if (time2Text != null && time2Text.StartsWith("-"))
                    {
                        elapsedTimeText = time1Text;
                        totalOrRemainingTimeText = time2Text.Substring(1);
                    }
                    else
                    {
                        var time1Parsed = TryParseMinutesSecondsTimeSpan(time1Text, out TimeSpan time1Span);
                        var time2Parsed = TryParseMinutesSecondsTimeSpan(time2Text, out TimeSpan time2Span);
                        if (time1Parsed && time2Parsed)
                        {
                            if (time1Span > time2Span)
                            {
                                totalOrRemainingTimeText = time1Text;
                                elapsedTimeText = time2Text;
                            }
                            else
                            {
                                totalOrRemainingTimeText = time2Text;
                                elapsedTimeText = time1Text;
                            }
                        }
                    }

                    if (elapsedTimeText != null && elapsedTimeText != previousElapsedTime)
                    {
                        previousElapsedTime = elapsedTimeText;

                        if (TryParseMinutesSecondsTimeSpan(elapsedTimeText, out TimeSpan elapsedSpan) &&
                            TryParseMinutesSecondsTimeSpan(totalOrRemainingTimeText, out TimeSpan remainingOrTotalSpan))
                        {
                            long calculatedDuration;
                            if (time1Text != null && time1Text.StartsWith("-") || time2Text != null && time2Text.StartsWith("-"))
                            {
                                calculatedDuration = (long)(elapsedSpan.TotalMilliseconds + remainingOrTotalSpan.TotalMilliseconds);
                            }
                            else
                            {
                                calculatedDuration = (long)remainingOrTotalSpan.TotalMilliseconds;
                            }

                            if (ItemDurationMs == 0 || ItemDurationMs != calculatedDuration)
                            {
                                ItemDurationMs = calculatedDuration;
                                PlaybackDurationChanged?.Invoke(ItemDurationMs.Value);
                            }

                            CurrentPositionMs = (long)elapsedSpan.TotalMilliseconds;
                            PlaybackProgress?.Invoke((long)CurrentPositionMs);
                        }
                    }
                }
                else if (wasPlaying)
                {
                    // Playback stopped
                    GD.Print("Karafun playback stopped (idle).");
                    wasPlaying = false;
                    previousElapsedTime = "";
                    ItemDurationMs = 0;
                    CurrentPositionMs = 0;
                }

                await Task.Delay(1000, cancellationToken).ContinueWith(task => { });
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                GD.PrintErr($"Error monitoring Karafun web player: {ex.Message}");
                await Task.Delay(5000, cancellationToken).ContinueWith(task => { });
            }
        }
        
        GD.Print("Karafun web player monitoring stopped.");
    }

    public override async Task<StatusCheckResult<KarafunStatus>> CheckStatus(IPage page)
    {
        string accountName = null;
        await page.GoToAsync("https://www.karafun.com/my/", WaitUntilNavigation.Networkidle0);

        // if they're logged in, there should be a main header section for their account name 
        var accountTitleWhenLoggedInSelector = ".main__header--account";
        var accountTitleWhenLoggedIn = await page.QuerySelectorAsync(accountTitleWhenLoggedInSelector);
        if (accountTitleWhenLoggedIn != null)
        {
            var accountNameText = await GetInnerTextContent(page, accountTitleWhenLoggedInSelector);
            if (!string.IsNullOrWhiteSpace(accountNameText))
            {
                if (accountNameText.StartsWith("Account"))
                {
                    accountNameText = accountNameText.Substring(7);
                }
                accountName = accountNameText.Replace("\n", "").Trim();
            }
        }

        // if they're not logged in, it would have redirected them to a login screen with the title "Log in to KaraFun"
        var pageTitleWhenNotLoggedInSelector = ".title-section";
        var pageTitleWhenNotLoggedIn = await page.QuerySelectorAsync(pageTitleWhenNotLoggedInSelector);
        if (pageTitleWhenNotLoggedIn != null)
        {
            var titleText = await GetInnerTextContent(page, pageTitleWhenNotLoggedInSelector);
            if (titleText == "Log in to KaraFun")
            {
                return new StatusCheckResult<KarafunStatus>(KarafunStatus.NotLoggedIn, accountName, "Karafun cannot function without an active subscription.");
            }
            else
            {
                return new StatusCheckResult<KarafunStatus>(KarafunStatus.Unknown, accountName, $"Page title found was '{titleText}'");
            }
        }
        
        // if they're logged in, the first subsection should be the text of their account status
        var firstSectionTitleSelector = ".title-section-tiny";
        var firstSectionTitle = await page.QuerySelectorAsync(firstSectionTitleSelector);
        if (firstSectionTitle != null)
        {
            var accountStatusText = await GetParentInnerTextContent(page, firstSectionTitleSelector);
            if (!string.IsNullOrWhiteSpace(accountStatusText))
            {
                if (accountStatusText.Contains("inactive", StringComparison.InvariantCultureIgnoreCase)
                    || accountStatusText.Contains("ended", StringComparison.InvariantCultureIgnoreCase))
                {
                    return new StatusCheckResult<KarafunStatus>(KarafunStatus.Inactive, accountName, accountStatusText);
                }
                else if (accountStatusText.Contains("active", StringComparison.InvariantCultureIgnoreCase))
                {
                    return new StatusCheckResult<KarafunStatus>(KarafunStatus.Active, accountName, accountStatusText);
                }
                else 
                {
                    return new StatusCheckResult<KarafunStatus>(KarafunStatus.Unknown, accountName, $"Account status was not parsed correctly: '{accountStatusText}'");
                }
            }
        }

        return new StatusCheckResult<KarafunStatus>(KarafunStatus.Unknown, accountName, "No sections were recognized.");
    }

}