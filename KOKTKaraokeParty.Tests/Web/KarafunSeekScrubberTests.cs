using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using PuppeteerSharp;
using Shouldly;
using Xunit;

namespace KOKTKaraokeParty.Tests.Web;

/// <summary>
/// Exercises the REAL <c>KarafunAutomator.SeekScrubberScript</c> — pulled out by
/// reflection so the production constant stays the single source of truth — inside
/// a headless Chromium. The goal is to prove the script picks the song-position
/// scrubber and never the volume control, and to pin down the exact shape it hands
/// back to <c>KarafunAutomator.Seek</c> (a <c>double[]</c>, or <c>null</c> when the
/// scrubber is not on the page).
///
/// The fixture mirrors the live Karafun player markup described in MACOS.md §17:
/// a top bar holding the volume range input, and a transport strip holding the seek
/// range input flanked by exactly two <c>.tabular-nums</c> time labels. The volume
/// input deliberately appears BEFORE the seek input in document order, so these
/// tests also prove the "closest ancestor wins" rule (not "first input wins").
///
/// These tests need a Chromium/Chrome binary. It is discovered at runtime (an
/// environment override, the browser the app downloads into its own user-data
/// directory, or a system install); if none is found the test returns early, so the
/// suite stays green on machines without a browser. On the dev machine the app's
/// downloaded Chromium is used.
/// </summary>
public class KarafunSeekScrubberTests
{
    private const string PlayerFixture = @"<!DOCTYPE html>
<html>
<head>
<style>
  body { margin: 0; }
  .topbar { display: flex; align-items: center; gap: 10px; padding: 14px; background: #1c1c1c; }
  .topbar input[type=range] { width: 120px; height: 18px; }
  .transport { display: flex; align-items: center; gap: 14px; padding: 18px; background: #2d2d2d; }
  .transport input[type=range] { width: 640px; height: 20px; }
  .tabular-nums { font-variant-numeric: tabular-nums; color: #fff; min-width: 40px; }
</style>
</head>
<body>
  <div class=""topbar"">
    <span>Volume</span>
    <input type=""range"" id=""volume"" min=""0"" max=""100"" value=""100"">
  </div>
  <div class=""transport"">
    <span class=""tabular-nums"">0:13</span>
    <input type=""range"" id=""seek"" min=""0"" max=""46"" value=""13"">
    <span class=""tabular-nums"">-0:33</span>
  </div>
</body>
</html>";

    private static string GetSeekScrubberScript()
    {
        var field = typeof(global::KarafunAutomator)
            .GetField("SeekScrubberScript", BindingFlags.NonPublic | BindingFlags.Static);
        field.ShouldNotBeNull("SeekScrubberScript constant should exist on KarafunAutomator");
        var value = field.GetValue(null);
        return value as string ?? throw new InvalidOperationException("SeekScrubberScript is not a string.");
    }

    private static async Task<double[]> GetBoxAsync(IPage page, string id)
    {
        return await page.EvaluateFunctionAsync<double[]>(@"(id) => {
            const r = document.getElementById(id).getBoundingClientRect();
            return [r.x, r.y, r.width, r.height];
        }", id);
    }

    /// <summary>
    /// Locates a Chromium/Chrome executable without hard-coding any machine-specific
    /// path: an environment override first, then the browser the app downloads into
    /// its own user-data directory, then the usual system install locations. Returns
    /// <c>null</c> when nothing is found so the caller can skip.
    /// </summary>
    private static string? FindChromium()
    {
        foreach (var name in new[] { "KOKT_TEST_CHROMIUM", "PUPPETEER_EXECUTABLE_PATH", "CHROME_PATH" })
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(value) && File.Exists(value))
            {
                return value;
            }
        }

        var candidates = new List<string>();
        if (OperatingSystem.IsMacOS())
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var appBrowserRoot = Path.Combine(appData, "KOKTKaraokeParty", "browser");
            if (Directory.Exists(appBrowserRoot))
            {
                candidates.AddRange(Directory.EnumerateFiles(appBrowserRoot, "Chromium", SearchOption.AllDirectories));
            }

            candidates.Add("/Applications/Google Chrome.app/Contents/MacOS/Google Chrome");
            candidates.Add("/Applications/Chromium.app/Contents/MacOS/Chromium");
        }
        else if (OperatingSystem.IsLinux())
        {
            candidates.Add("/usr/bin/google-chrome");
            candidates.Add("/usr/bin/chromium");
            candidates.Add("/usr/bin/chromium-browser");
        }
        else if (OperatingSystem.IsWindows())
        {
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            candidates.Add(Path.Combine(programFiles, @"Google\Chrome\Application\chrome.exe"));
            candidates.Add(Path.Combine(programFilesX86, @"Google\Chrome\Application\chrome.exe"));
        }

        return candidates.FirstOrDefault(File.Exists);
    }

    private static async Task<IBrowser> LaunchChromiumAsync(string executablePath)
    {
        return await Puppeteer.LaunchAsync(new LaunchOptions
        {
            ExecutablePath = executablePath,
            Headless = true,
            DefaultViewport = new ViewPortOptions { Width = 1280, Height = 800 },
            Timeout = 60000,
            Args = new[] { "--no-sandbox", "--disable-dev-shm-usage", "--disable-gpu" },
        });
    }

    [Fact]
    public async Task SeekScrubberScript_SelectsSeekBar_NeverVolume()
    {
        var chromium = FindChromium();
        if (chromium == null)
        {
            return; // No browser available on this machine — skip.
        }

        await using var browser = await LaunchChromiumAsync(chromium);
        await using var page = await browser.NewPageAsync();
        await page.SetContentAsync(PlayerFixture);

        var result = await page.EvaluateFunctionAsync<double[]>(GetSeekScrubberScript(), 0.5);
        var seekBox = await GetBoxAsync(page, "seek");
        var volumeBox = await GetBoxAsync(page, "volume");

        // Shape: [1, clickable, x, y, width, height].
        result.ShouldNotBeNull("the script should find the scrubber on a playing page");
        result.Length.ShouldBe(6);
        result[0].ShouldBe(1); // found
        result[1].ShouldBe(1); // clickable — the fixture gives the seek bar a real box

        // The returned box must be the SEEK input's box ...
        Math.Abs(result[2] - seekBox[0]).ShouldBeLessThan(1.0);
        Math.Abs(result[3] - seekBox[1]).ShouldBeLessThan(1.0);
        Math.Abs(result[4] - seekBox[2]).ShouldBeLessThan(1.0);
        Math.Abs(result[5] - seekBox[3]).ShouldBeLessThan(1.0);

        // ... and clearly NOT the volume's (different width and vertical position).
        Math.Abs(result[4] - volumeBox[2]).ShouldBeGreaterThan(1.0);
    }

    [Fact]
    public async Task SeekScrubberScript_ReturnsNull_WhenFewerThanTwoTimeLabels()
    {
        var chromium = FindChromium();
        if (chromium == null)
        {
            return; // No browser available on this machine — skip.
        }

        await using var browser = await LaunchChromiumAsync(chromium);
        await using var page = await browser.NewPageAsync();
        // Only a volume input and a single time label — no transport strip / seek bar.
        await page.SetContentAsync(@"<body>
            <input type=""range"" id=""volume"" min=""0"" max=""100"" value=""100"">
            <span class=""tabular-nums"">0:00</span>
        </body>");

        // Pins the not-found contract: JS `null` deserializes to a null double[],
        // which is exactly what KarafunAutomator.Seek checks for.
        var result = await page.EvaluateFunctionAsync<double[]>(GetSeekScrubberScript(), 0.5);
        result.ShouldBeNull("with fewer than two time labels the script must return null");
    }

    [Fact]
    public async Task SeekScrubberScript_ReturnsNull_WhenNoRangeInputs()
    {
        var chromium = FindChromium();
        if (chromium == null)
        {
            return; // No browser available on this machine — skip.
        }

        await using var browser = await LaunchChromiumAsync(chromium);
        await using var page = await browser.NewPageAsync();
        // Two time labels but no range inputs at all — nothing to select.
        await page.SetContentAsync(@"<body>
            <span class=""tabular-nums"">0:13</span>
            <span class=""tabular-nums"">-0:33</span>
        </body>");

        var result = await page.EvaluateFunctionAsync<double[]>(GetSeekScrubberScript(), 0.5);
        result.ShouldBeNull("with no range inputs the script must return null");
    }
}