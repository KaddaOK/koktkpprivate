using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Chickensoft.AutoInject;
using Chickensoft.GodotNodeInterfaces;
using Chickensoft.Introspection;
using Godot;
using PuppeteerSharp;

public interface IBrowserProviderNode : INode
{
    void Initialize();
    void SetSettings(Settings settings);
    Task CheckStatus(bool checkYouTube = true, bool checkKarafun = true);
    /// <summary>
    /// Fetches a page's HTML using the managed headless browser.
    /// Needed for sites behind a JS bot challenge (e.g. karafun.com's F5
    /// Distributed Cloud challenge): plain HTTP clients (curl, HttpClient)
    /// only receive the challenge shell, while a real Chromium passes through.
    /// </summary>
    Task<string> FetchPageHtmlAsync(string url, CancellationToken cancellationToken = default);
    event BrowserAvailabilityStatusEventHandler BrowserAvailabilityStatusChecked;
    event YouTubeStatusEventHandler YouTubeStatusChecked;
    event KarafunStatusEventHandler KarafunStatusChecked;

    Task LaunchControlledBrowser(Settings settings);
    Task LaunchControlledBrowser(); // Backward compatibility
    Task LaunchKarafunWebPlayer(Settings settings);
    Task<Process> LaunchUncontrolledBrowser(Settings settings, params string[] sites);
    Task<Process> LaunchUncontrolledBrowser(params string[] sites); // Backward compatibility
    Task CloseControlledBrowser();
    Task PlayYoutubeUrl(string url, CancellationToken cancellationToken);
    Task PlayKarafunUrl(string url, CancellationToken cancellationToken);
    Task PauseKarafun();
    Task ResumeKarafun();
    Task SeekKarafun(long positionMs);
    Task ToggleYoutubePlayback();
    Task SeekYouTube(long positionMs);

    event BrowserProviderNode.PlaybackProgressEventHandler PlaybackProgress;
    event BrowserProviderNode.PlaybackDurationChangedEventHandler PlaybackDurationChanged;
}

public enum BrowserAvailabilityStatus
{
    NotStarted,
    Checking,
    Downloading,
    Ready,
    Busy,
    FatalError
}

public delegate void BrowserAvailabilityStatusEventHandler(StatusCheckResult<BrowserAvailabilityStatus> status);
public delegate void YouTubeStatusEventHandler(StatusCheckResult<YouTubeStatus> status);
public delegate void KarafunStatusEventHandler(StatusCheckResult<KarafunStatus> status);

[Meta(typeof(IAutoNode))]
public partial class BrowserProviderNode : Node, IBrowserProviderNode
{
    private static SupportedBrowser _browserType = SupportedBrowser.Chromium; // TODO: make configurable

    public override void _Notification(int what) => this.Notify(what);

    private IBrowser _headlessBrowser;
    private IBrowser _headedBrowser;
    //private int _uncontrolledBrowserPid = -1;
    private Process _uncontrolledBrowserProcess;
    private IPage _page; // TODO: rename
    private IPage _karafunWebPlayerPage;
    private CancellationTokenSource _karafunMonitoringCts;
    private IBrowserFetcher _browserFetcher;
    private Settings _settings;
    // Serializes browser-based page fetches so two concurrent fetches can't try to
    // launch Chromium against the same user-data dir (Chromium's profile lock).
    private readonly SemaphoreSlim _fetchPageHtmlGate = new SemaphoreSlim(1, 1);

    public event BrowserAvailabilityStatusEventHandler BrowserAvailabilityStatusChecked;
    public event YouTubeStatusEventHandler YouTubeStatusChecked;
    public event KarafunStatusEventHandler KarafunStatusChecked;
    public delegate void PlaybackProgressEventHandler(long progressMs);
    public delegate void PlaybackDurationChangedEventHandler(long durationMs);
    public event PlaybackProgressEventHandler PlaybackProgress;
    public event PlaybackDurationChangedEventHandler PlaybackDurationChanged;

    #region Initialized Dependencies

    private IYoutubeAutomator _youtubeAutomator { get; set; }
    private IKarafunAutomator _karafunAutomator { get; set; }

    public void SetupForTesting(IYoutubeAutomator youtubeAutomator, IKarafunAutomator karafunAutomator, IBrowserFetcher browserFetcher)
    {
        _youtubeAutomator = youtubeAutomator;
        _karafunAutomator = karafunAutomator;
        _browserFetcher = browserFetcher;
    }

    public void Initialize()
    {
        _youtubeAutomator = new YoutubeAutomator();
        _youtubeAutomator.PlaybackProgress += (progressMs) => PlaybackProgress?.Invoke(progressMs);
        _youtubeAutomator.PlaybackDurationChanged += (durationMs) => PlaybackDurationChanged?.Invoke(durationMs);
        _karafunAutomator = new KarafunAutomator();
        _karafunAutomator.PlaybackProgress += (progressMs) => PlaybackProgress?.Invoke(progressMs);
        _karafunAutomator.PlaybackDurationChanged += (durationMs) => PlaybackDurationChanged?.Invoke(durationMs);
        _browserFetcher = Puppeteer.CreateBrowserFetcher(new BrowserFetcherOptions
        {
            Browser = _browserType,
            Path = ProjectSettings.GlobalizePath("user://browser")
        });
    }

    public void SetSettings(Settings settings)
    {
        _settings = settings;
    }

    #endregion

    public async Task CheckStatus(bool checkYouTube = true, bool checkKarafun = true)
    {
        // you have to check the browser in order to check the status
        string path;
        try
        {
            GD.Print("Checking browser status...");
            BrowserAvailabilityStatusChecked?.Invoke(
                    new StatusCheckResult<BrowserAvailabilityStatus>(
                        BrowserAvailabilityStatus.Checking,
                        null,
                        null));
            var browserRevision = await CheckForBrowser(_browserFetcher);
            if (browserRevision == null)
            {
                GD.Print("Downloading browser...");
                BrowserAvailabilityStatusChecked?.Invoke(
                    new StatusCheckResult<BrowserAvailabilityStatus>(
                        BrowserAvailabilityStatus.Downloading,
                        null,
                        null));
                var revisionInfo = await _browserFetcher.DownloadAsync();
                browserRevision = revisionInfo?.BuildId;
            }
            path = _browserFetcher.GetExecutablePath(browserRevision);
            GD.Print($"Browser ready at {path}");
            BrowserAvailabilityStatusChecked?.Invoke(
                new StatusCheckResult<BrowserAvailabilityStatus>(
                    BrowserAvailabilityStatus.Ready,
                    $"{_browserType} {browserRevision}",
                    path));
        }
        catch (System.Exception ex)
        {
            GD.PrintErr($"Browser status check failed: {ex.Message}");
            BrowserAvailabilityStatusChecked?.Invoke(
                new StatusCheckResult<BrowserAvailabilityStatus>(BrowserAvailabilityStatus.FatalError, null, ex.Message));
            if (checkYouTube)
            {
                YouTubeStatusChecked?.Invoke(new StatusCheckResult<YouTubeStatus>(
                    YouTubeStatus.FatalError, null, "Could not check YouTube status because browser access failed."));
            }
            if (checkKarafun)
            {
                KarafunStatusChecked?.Invoke(new StatusCheckResult<KarafunStatus>(
                    KarafunStatus.FatalError, null, "Could not check Karafun status because browser access failed."));
            }
            return;
        }

        IBrowser browserToUse = null;
        bool iOwnThisBrowser = false;
        if (_headedBrowser != null && !_headedBrowser.IsClosed)
        {
            // TODO: consider this case. because if they're dicking around with this while someone is singing it could be a real mess...
            browserToUse = _headedBrowser;
            GD.PrintErr("There is a visible browser already in use!");
            BrowserAvailabilityStatusChecked?.Invoke(
                new StatusCheckResult<BrowserAvailabilityStatus>(
                    BrowserAvailabilityStatus.Busy,
                    _headedBrowser.Process?.Id.ToString(),
                    "There is a visible browser already in use."));
        }
        else if (_headlessBrowser != null && !_headlessBrowser.IsClosed)
        {
            browserToUse = _headlessBrowser;
            GD.PrintErr("A headless browser already exists, which is odd.");
            BrowserAvailabilityStatusChecked?.Invoke(
                new StatusCheckResult<BrowserAvailabilityStatus>(
                    BrowserAvailabilityStatus.Busy,
                    _headedBrowser.Process?.Id.ToString(),
                    "A headless browser already exists, which is odd."));
        }

        if (browserToUse == null)
        {
            iOwnThisBrowser = true;
            _headlessBrowser = await CreateBrowser(path, true);
            browserToUse = _headlessBrowser;
        }

        var concurrentChecks = new List<Task>();
        if (checkYouTube)
        {
            concurrentChecks.Add(Task.Run(async () =>
            {
                var youTubeCheckPage = await browserToUse.NewPageAsync();
                Callable.From(() =>
                    YouTubeStatusChecked?.Invoke(new StatusCheckResult<YouTubeStatus>(YouTubeStatus.Checking, null, null))
                    ).CallDeferred();
                var youTubeStatusResult = await _youtubeAutomator.CheckStatus(youTubeCheckPage);
                Callable.From(() =>
                    YouTubeStatusChecked?.Invoke(youTubeStatusResult)
                    ).CallDeferred();
                await youTubeCheckPage.CloseAsync();
            }));
        }
        if (checkKarafun)
        {
            concurrentChecks.Add(Task.Run(async () =>
            {
                var karafunCheckPage = await browserToUse.NewPageAsync();
                Callable.From(() =>
                    KarafunStatusChecked?.Invoke(new StatusCheckResult<KarafunStatus>(KarafunStatus.Checking, null, null))
                    ).CallDeferred();
                var karafunStatusResult = await _karafunAutomator.CheckStatus(karafunCheckPage);
                Callable.From(() =>
                    KarafunStatusChecked?.Invoke(karafunStatusResult)
                    ).CallDeferred();
                await karafunCheckPage.CloseAsync();
            }));
        }

        await Task.WhenAll(concurrentChecks);

        if (iOwnThisBrowser)
        {
            await browserToUse.CloseAsync();
            await browserToUse.DisposeAsync();
        }
    }

    public async Task<string> FetchPageHtmlAsync(string url, CancellationToken cancellationToken = default)
    {
        // karafun.com (and some other sites) sit behind an F5 Distributed Cloud JS
        // "client challenge": plain HTTP clients (curl, HttpClient) receive a small
        // challenge shell instead of the real page, but a real Chromium passes the
        // challenge transparently. Fetch through the managed browser so the caller
        // gets the real HTML (e.g. the room page's `const Settings = {...}` block).
        await _fetchPageHtmlGate.WaitAsync(cancellationToken);
        try
        {
            var executablePath = await EnsureBrowser();

            // Use a dedicated user-data dir so this browser doesn't fight the
            // status-check or playback browsers over Chromium's profile lock.
            var userDataDir = ProjectSettings.GlobalizePath("user://headless_fetch_profile");
            Directory.CreateDirectory(userDataDir);

            GD.Print($"Fetching page HTML via headless browser: {url}");
            var browser = await CreateBrowser(executablePath, true, 0, userDataDir);
            try
            {
                var page = await browser.NewPageAsync();
                await page.SetBypassCSPAsync(true);

                try
                {
                    await page.GoToAsync(url, WaitUntilNavigation.Networkidle2);
                }
                catch (Exception ex) when (ex is WaitTaskTimeoutException or NavigationException)
                {
                    // Network idle may never settle (challenge reloads, websockets, etc.),
                    // but the page content may still be usable.
                    GD.Print($"Navigation to {url} did not complete cleanly ({ex.Message}); checking content anyway.");
                }

                return await page.GetContentAsync();
            }
            finally
            {
                try
                {
                    await browser.CloseAsync();
                    await browser.DisposeAsync();
                }
                catch (Exception ex)
                {
                    GD.PrintErr($"Error closing fetch browser: {ex.Message}");
                }
            }
        }
        finally
        {
            _fetchPageHtmlGate.Release();
        }
    }

    private async Task<IBrowser> CreateBrowser(string executablePath, bool isHeadless = false, int monitorId = 0, string userDataDir = null)
    {
        try
        {
            var argsList = new List<string>();
            
            if (!isHeadless)
            {
                // Add monitor positioning arguments for headed browser
                argsList.AddRange(GetMonitorPositionArgs(monitorId));
            }
            
            // Add browser-specific args
            if (_browserType != SupportedBrowser.Firefox)
            {
                argsList.AddRange(new[] {
                    //"--start-fullscreen", // browser fullscreen on launch actually makes karafun stretch wrong :(
                    "--no-default-browser-check", // Skip the default browser check
                    "--start-maximized" // Launch maximized
                });
            }
            
            return await Puppeteer.LaunchAsync(new LaunchOptions
            {
                Headless = isHeadless, // Show the browser
                DefaultViewport = null, // Fullscreen viewport
                Browser = _browserType,
                ExecutablePath = executablePath,
                Args = argsList.ToArray(),
                IgnoredDefaultArgs = _browserType == SupportedBrowser.Firefox ? null 
                : new[] {
                    "--enable-automation", // Disable the "Chrome is being controlled by automated test software" notification
                    "--enable-blink-features=IdleDetection" // May or may not get some message about that
                },
                UserDataDir = userDataDir ?? GetBrowserUserProfileDir() // Path to store user session
            });
        }
        catch (ProcessException ex)
        {
            GD.Print($"Failed to launch browser: {Utils.GetAllPossibleExceptionInfo(ex)}");
            throw;
        }
    }

    public async Task<Process> LaunchUncontrolledBrowser(Settings settings, params string[] sites)
    {
        var executablePath = await EnsureBrowser();
        GD.Print($"Browser executable: {executablePath}");
        var userDataDir = GetBrowserUserProfileDir();
        GD.Print($"User data directory: {userDataDir}");
        
        // Get monitor position for the specified monitor
        var monitorArgs = GetMonitorPositionArgs(settings.DisplayScreenMonitor);
        
        var paramsList = new List<string> { $"--user-data-dir=\"{userDataDir}\"" };
        paramsList.AddRange(monitorArgs);
        paramsList.AddRange(sites);
        var paramsArray = paramsList.ToArray();
        
        GD.Print($"Launching browser with parameters: {string.Join("|", paramsArray)}");
        //_uncontrolledBrowserPid = OS.CreateProcess(executablePath, paramsArray);
        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            Arguments = string.Join(" ", paramsArray),
            UseShellExecute = false,   // Important for redirecting IO and for cross-platform use
            CreateNoWindow = true,     // Optional
        };

        _uncontrolledBrowserProcess = new Process
        {
            StartInfo = startInfo,
            EnableRaisingEvents = true
        };

        _uncontrolledBrowserProcess.Exited += (sender, e) =>
        {
            GD.Print("Browser process exited.");
            // TODO: emit an event here?
        };

        _uncontrolledBrowserProcess.Start();
        return _uncontrolledBrowserProcess;
    }

    // Backward compatibility wrapper  
    public async Task<Process> LaunchUncontrolledBrowser(params string[] sites)
    {
        return await LaunchUncontrolledBrowser(_settings, sites);
    }

    public async Task LaunchControlledBrowser(Settings settings)
    {
        var executablePath = await EnsureBrowser();
        var userDataDir = GetBrowserUserProfileDir();
        GD.Print($"User data directory: {userDataDir}");
        Directory.CreateDirectory(userDataDir); // Ensure the directory exists

        // Launch the browser
        if (_headedBrowser == null)
        {
            _headedBrowser = await CreateBrowser(executablePath, false, settings.DisplayScreenMonitor);
        }
        // get the initial page(s), and then
        var initialPages = await _headedBrowser.PagesAsync();
        // create a new page, and then
        _page = await _headedBrowser.NewPageAsync();
        // add custom CSS to make it less intrusive to wait for the fullscreen button
        await _page.SetBypassCSPAsync(true);
        await _page.EvaluateExpressionOnNewDocumentAsync(@"
            const windowTimeout = () => {
                const head = document.getElementsByTagName('head');
                if (head && head.length > 0) {
                    console.log('creating style element');
                    const style = document.createElement('style');
                    style.type = 'text/css';
                    style.innerHTML = 
                    `
                    /* Helps for Karafun; YouTube doesn't care */
                    body { background-color: black !important; }

                    /* Hides for Karafun that don't affect YouTube */
                    #app .left { display: none !important; }
                    #app .queue { display: none !important; }

                    /* Hides for YouTube that don't affect Karafun */
                    #secondary { display: none; }
                    #below { display: none; }
                    #ytd-player { width: 100%; height: 100% }
                    .html5-video-container { width: 100%; height: 100% }
                    #center { opacity: 0; }
                    .ytp-endscreen-content { opacity: 0; }
                    `;
                    head[0].appendChild(style);
                } else {
                    console.log('no head element found; trying again in 10 ms');
                    window.setTimeout(windowTimeout, 10);
                }
            };
            window.setTimeout(windowTimeout, 0);
        ");

        // close the initial page(s) because, well, otherwise weird shenanigans happen
        foreach (var initialPage in initialPages)
        {
            await initialPage.CloseAsync();
        }
    }

    public async Task CloseControlledBrowser()
    {
        if (_headlessBrowser != null)
        {
            await _headlessBrowser.CloseAsync();
            _headlessBrowser = null;
        }
        if (_headedBrowser != null)
        {
            await _headedBrowser.CloseAsync();
            _headedBrowser = null;
        }
    }

    // Backward compatibility wrapper
    public async Task LaunchControlledBrowser()
    {
        await LaunchControlledBrowser(_settings);
    }

    public string GetBrowserUserProfileDir()
    {
        return ProjectSettings.GlobalizePath("user://browser_user_profile");
    }

    private string[] GetMonitorPositionArgs(int monitorId)
    {
        // Ensure monitor ID is within valid range
        var screenCount = DisplayServer.GetScreenCount();
        if (monitorId < 0 || monitorId >= screenCount)
        {
            monitorId = 0; // Default to primary monitor
        }

        // Get monitor bounds
        var screenRect = DisplayServer.ScreenGetUsableRect(monitorId);
        var x = (int)screenRect.Position.X;
        var y = (int)screenRect.Position.Y;
        var width = (int)screenRect.Size.X;
        var height = (int)screenRect.Size.Y;

        return new[] {
            $"--window-position={x},{y}",
            $"--window-size={width},{height}",
            "--start-maximized"
        };
    }

    private async Task<string> CheckForBrowser(IBrowserFetcher fetcher)
    {
        return await Task.Run(() =>
        {
            var installedBrowsers = fetcher.GetInstalledBrowsers();
            var browserRevision = installedBrowsers.FirstOrDefault(a => a.Browser == _browserType)?.BuildId;
            return browserRevision;
        });
    }


    #region TODO this is all stupid
    // TODO: is any of this used?  Seems like a lot of it is also on BrowserProviderNode...
    private static IBrowserFetcher GetBrowserFetcher()
    {
        var downloadPath = ProjectSettings.GlobalizePath("user://browser");
        return Puppeteer.CreateBrowserFetcher(new BrowserFetcherOptions
        {
            Browser = _browserType,
            Path = downloadPath
        });
    }

    public async Task<string> EnsureBrowser() // only used from BrowserProviderNode
    {
        GD.Print("Ensuring browser...");
        var fetcher = GetBrowserFetcher();
        var browserRevision = await CheckForBrowser(fetcher);

        if (browserRevision == null)
        {
            GD.Print("Downloading browser...");
            var revisionInfo = await fetcher.DownloadAsync();
            browserRevision = revisionInfo.BuildId;
        }

        var path = fetcher.GetExecutablePath(browserRevision);
        GD.Print($"Browser is ready ({_browserType} {browserRevision} at {path}).");
        return path;
    }

#endregion
    
    public async Task PlayYoutubeUrl(string url, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            throw new ArgumentNullException(nameof(url));
        }
        await LaunchControlledBrowser(_settings);
        await _youtubeAutomator.PlayYoutubeUrl(_page, url, cancellationToken);
    }

    public async Task SeekYouTube(long positionMs) => await _youtubeAutomator.Seek(_page, positionMs);

    public async Task ToggleYoutubePlayback() => await _youtubeAutomator.ToggleYoutubePlayback(_page);

    public async Task PauseKarafun() => await _karafunAutomator.PauseKarafun(_page);
    public async Task ResumeKarafun() => await _karafunAutomator.ResumeKarafun(_page);

    public async Task PlayKarafunUrl(string url, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            throw new ArgumentNullException(nameof(url));
        }

        await LaunchControlledBrowser(_settings);

        await _karafunAutomator.PlayKarafunUrl(_page, url, cancellationToken);
    }

    public async Task SeekKarafun(long positionMs) => await _karafunAutomator.Seek(_page, positionMs);
    
    /// <summary>
    /// Launch the Karafun web player in a controlled browser and start monitoring for progress updates.
    /// This is used with the remote control approach where the web player runs continuously.
    /// </summary>
    public async Task LaunchKarafunWebPlayer(Settings settings)
    {
        // Stop any existing monitoring
        if (_karafunMonitoringCts != null)
        {
            _karafunMonitoringCts.Cancel();
            _karafunMonitoringCts.Dispose();
            _karafunMonitoringCts = null;
        }
        
        // Launch or reuse the controlled browser
        if (_headedBrowser == null || _headedBrowser.IsClosed)
        {
            await LaunchControlledBrowser(settings);
        }
        
        // Create a new page for the Karafun web player if needed
        if (_karafunWebPlayerPage == null || _karafunWebPlayerPage.IsClosed)
        {
            _karafunWebPlayerPage = await _headedBrowser.NewPageAsync();
            await _karafunWebPlayerPage.SetBypassCSPAsync(true);
        }
        
        // Navigate to the Karafun web player
        GD.Print("Launching Karafun web player at https://www.karafun.com/web/discover/");
        await _karafunWebPlayerPage.GoToAsync("https://www.karafun.com/web/discover/", WaitUntilNavigation.Networkidle2);
        
        // Start monitoring the web player for playback progress
        _karafunMonitoringCts = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            try
            {
                await _karafunAutomator.MonitorKarafunWebPlayer(_karafunWebPlayerPage, _karafunMonitoringCts.Token);
            }
            catch (Exception ex)
            {
                GD.PrintErr($"Karafun web player monitoring error: {ex.Message}");
            }
        });
        
        GD.Print("Karafun web player launched and monitoring started.");
    }
}