using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using LibVLCSharp.Shared;

public interface IVlcMp4Player : IItemPlayer
{
    Task GeneratePluginsCache();
    Task InitializeVlc();
}

public class VlcMp4Player : IVlcMp4Player
{
    private static readonly object LibVlcInitLock = new object();
    private static bool libVlcInitialized;

    // The Godot window this player embeds its video output into. It is handed to the
    // player by its owner (e.g. DisplayScreen) instead of being guessed from the
    // window list at playback time.
    private readonly Window targetWindow;

    private IntPtr windowHandle;
    private MediaPlayer vlcMediaPlayer;
    private LibVLC libVLC;

    public VlcMp4Player()
    {
    }

    public VlcMp4Player(Window targetWindow)
    {
        this.targetWindow = targetWindow;
    }

    public bool IsPlaying => vlcMediaPlayer?.IsPlaying ?? false;

    public bool IsPaused => vlcMediaPlayer?.Media?.State == VLCState.Paused;

    public string CurrentPath { get; private set; }

    public long? CurrentPositionMs => vlcMediaPlayer?.Time;

    public long? ItemDurationMs => vlcMediaPlayer?.Length;

    public event PlaybackFinishedEventHandler PlaybackFinished;
    public event PlaybackProgressEventHandler PlaybackProgress;
    public event PlaybackDurationChangedEventHandler PlaybackDurationChanged;

    // The native libvlc libraries have to be loaded before the first LibVLC instance
    // is created. LibVLCSharp searches for them under <app dir>/libvlc/<platform-arch>/lib,
    // which is exactly where the VideoLAN.LibVLC.Mac / VideoLAN.LibVLC.Windows NuGet
    // packages place them (LibVLCSharp 3.10.x with LibVLC packages 3.1.3.2+ / 3.0.24+).
    // On macOS this used to be skipped entirely, which made every new LibVLC() throw.
    private static void EnsureLibVlcInitialized()
    {
        if (libVlcInitialized)
        {
            return;
        }

        lock (LibVlcInitLock)
        {
            if (libVlcInitialized)
            {
                return;
            }

            try
            {
                Core.Initialize();
            }
            catch (Exception ex)
            {
                GD.PrintErr($"Core.Initialize() failed with the default search paths: {ex.Message}");

                // Fall back to pointing LibVLCSharp straight at the arch-specific folder.
                string archFolder = OperatingSystem.IsWindows()
                    ? RuntimeInformation.ProcessArchitecture switch
                    {
                        Architecture.X86 => "win-x86",
                        Architecture.Arm64 => "win-arm64",
                    _ => "win-x64"
                    }
                    : RuntimeInformation.ProcessArchitecture switch
                    {
                        Architecture.X64 => "osx-x64",
                        Architecture.Arm64 => "osx-arm64",
                        _ => null
                    };

                if (archFolder is null)
                {
                    throw;
                }

                var explicitDirectory = Path.Combine(AppContext.BaseDirectory, "libvlc", archFolder, "lib");
                GD.Print($"Retrying Core.Initialize() with explicit path: {explicitDirectory}");
                Core.Initialize(explicitDirectory);
            }

            libVlcInitialized = true;
        }
    }

    public Task Pause()
    {
        if (vlcMediaPlayer?.IsPlaying ?? false)
        {
            vlcMediaPlayer.Pause();
        }
        return Task.CompletedTask;
    }

    public Task Resume()
    {
        if (vlcMediaPlayer?.Media != null 
            && vlcMediaPlayer.Media.State == VLCState.Paused)
        {
            vlcMediaPlayer.Play();
        }
        return Task.CompletedTask;
    }

    public Task TogglePaused(bool isPause)
    {
        if (isPause)
        {
            Pause();
        }
        else
        {
            Resume();
        }
        return Task.CompletedTask;
    }

    public Task Seek(long positionMs)
    {
        if (vlcMediaPlayer?.Media != null)
        {
                if (positionMs < 0)
                {
                    positionMs = 0;
                }
                if (positionMs > vlcMediaPlayer.Media.Duration)
                {
                    positionMs = vlcMediaPlayer.Media.Duration;
                }
                vlcMediaPlayer.SeekTo(TimeSpan.FromMilliseconds(positionMs));
        }
        return Task.CompletedTask;
    }

    public async Task GeneratePluginsCache()
    {
        await Task.Run(() =>
        {
            EnsureLibVlcInitialized();
            using var pluginsCacheResetter = new LibVLC("--reset-plugins-cache");
        });
    }

    public async Task InitializeVlc()
    {
        await Task.Run(() =>
        {
            EnsureLibVlcInitialized();
            libVLC ??= new LibVLC();
        });
    }

    public async Task Start(string videoPath, CancellationToken cancellationToken)
    {
        EnsureLibVlcInitialized();
        libVLC ??= new LibVLC();
        vlcMediaPlayer = new MediaPlayer(libVLC);
        // Create a new Media instance with the path to the video file
        var media = new Media(libVLC, new Uri(videoPath)); 

        // force it to get the media's metadata (including duration, which it won't calculate otherwise)
        await media.Parse();
        PlaybackDurationChanged?.Invoke(media.Duration);

        // Embed the video output into the Godot window this player belongs to
        EmbedVideoInTargetWindow();

        // Play the video
        CurrentPath = videoPath;
        vlcMediaPlayer.Play(media);

        // because we awaited media.Parse(), the duration should now be known. But let's subscribe just in case
        vlcMediaPlayer.Media.DurationChanged += (sender, args) => {
            if (args.Duration > 0)
            {
                GD.Print($"Duration changed: {args.Duration}");
                PlaybackDurationChanged?.Invoke(args.Duration);
            }
        };

        vlcMediaPlayer.TimeChanged += (sender, args) => {
            if (args.Time > 0)
            {
                PlaybackProgress?.Invoke(args.Time);
            }
        };

        // Subscribe to the EndReached event so we can clean up and report back when the video ends
        vlcMediaPlayer.EndReached += MediaPlayerOnEndReached;

        GD.Print($"Video playback started for {CurrentPath} (IsPlaying: {vlcMediaPlayer.IsPlaying})");

        // We can clean up the Media instance now
        media.Dispose();
    }

    // Embeds the video output into the native view/window of the target Godot window.
    // Every platform needs a different native handle:
    //   macOS:       NSView*    -> MediaPlayer.NsObject (DisplayServer.HandleType.WindowView)
    //   Windows:     HWND       -> MediaPlayer.Hwnd     (DisplayServer.HandleType.WindowHandle)
    //   Linux (X11): X11 window -> MediaPlayer.XWindow  (DisplayServer.HandleType.WindowHandle)
    private void EmbedVideoInTargetWindow()
    {
        if (targetWindow is null)
        {
            GD.PrintErr("VlcMp4Player was created without a target window; the video will be audio-only.");
            return;
        }

        var handleType = OperatingSystem.IsMacOS()
            ? DisplayServer.HandleType.WindowView
            : DisplayServer.HandleType.WindowHandle;

        windowHandle = (IntPtr)DisplayServer.WindowGetNativeHandle(handleType, targetWindow.GetWindowId());
        if (windowHandle == IntPtr.Zero)
        {
            GD.PrintErr($"Could not get a native handle for target window {targetWindow.GetWindowId()}; the video will be audio-only.");
            return;
        }

        GD.Print($"Embedding video into window {targetWindow.GetWindowId()} (native handle {windowHandle})");

        if (OperatingSystem.IsMacOS())
        {
            vlcMediaPlayer.NsObject = windowHandle;
        }
        else if (OperatingSystem.IsWindows())
        {
            vlcMediaPlayer.Hwnd = windowHandle;
        }
        else if (OperatingSystem.IsLinux())
        {
            vlcMediaPlayer.XWindow = (uint)windowHandle;
        }
    }

    private async void MediaPlayerOnEndReached(object sender, EventArgs e)
    {
        // There will be issues if you try to clean up exactly when the video ends
        // so we'll wait a tiny bit before cleaning up
        await Task.Delay(100);
        // Clean up
        vlcMediaPlayer?.Dispose();
        vlcMediaPlayer = null;

        PlaybackFinished?.Invoke(CurrentPath);

        CurrentPath = null;
    }

    public async Task Stop()
    {
        if (vlcMediaPlayer?.IsPlaying ?? false)
        {
            vlcMediaPlayer?.Stop();
        }
        await Task.Delay(100);
        vlcMediaPlayer?.Dispose();
        vlcMediaPlayer = null;
        CurrentPath = null;
    }
}