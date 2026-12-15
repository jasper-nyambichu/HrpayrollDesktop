using HrpayrollDesktop.Auth;
using HrpayrollDesktop.Local;
using HrpayrollDesktop.OfflineQueue;
using HrpayrollDesktop.Sync;
using HrpayrollDesktop.Terminal;
using System;
using System.ComponentModel;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace HrpayrollDesktop;

public partial class ShellWindow : Window
{
    private const double TitleStripHeight = 36;
    private static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(3);

    private readonly AttendanceEngine _engine;
    private readonly ITerminalAdapter _adapter;
    private readonly LocalAttendanceStore _store;
    private readonly DispatcherTimer _idleTimer;
    private readonly DispatcherTimer _recentTimer;
    private readonly DispatcherTimer _syncTimer;
    private DateTime _lastActivityUtc = DateTime.UtcNow;
    private bool _allowExit;
    private bool _exitPromptOpen;
    private readonly BackendApiClient _apiClient;
    private bool _readerConnected;

    public ShellWindow(AttendanceEngine engine, ITerminalAdapter adapter, BackendApiClient apiClient, LocalAttendanceStore store)
    {
        InitializeComponent();

        _engine = engine;
        _adapter = adapter;
        _store = store;
        _apiClient = apiClient;

        Popups.MakeCurrent();
        Login.Initialize(apiClient, adapter);
        ManagerConsole.Initialize(engine, adapter, apiClient, store);
        ManualCheckIn.Initialize(apiClient, store);

        // ---- Navigation between the surfaces ----
        Kiosk.ManagerLoginRequested += ShowLogin;
        Kiosk.ManualCheckInRequested += ShowManualCheckInLogin;
        ManualCheckIn.DoneRequested += () =>
        {
            if (ManualCheckIn.OpenedFromConsole) BackToConsole();
            else LockToKiosk();
        };
        ManagerConsole.ManualCheckInRequested += session =>
        {
            ManagerConsole.Visibility = Visibility.Collapsed;
            ManualCheckIn.StartSession(session, fromConsole: true);
            ManualCheckIn.Visibility = Visibility.Visible;
            Touch();
        };
        ManualCheckIn.CheckedIn += RefreshToday;
        Kiosk.ScanRequested += OnScanRequested;
        Kiosk.SeeAllRequested += ShowTodayList;
        Kiosk.HelpRequested += ShowHowItWorks;
        Kiosk.SyncStatusRequested += ShowSyncStatus;
        Login.Cancelled += HideLogin;
        Login.LoginSucceeded += OnLoginSucceeded;
        Login.ForeignSetupCleared += () =>
        {
            _engine.ResetLocalState();
            RefreshToday();
            RefreshSync();
            UpdateStationLabel();
        };
        // A new reader key: send what was saved meanwhile now, and reload names and fingerprints with it.
        Login.ReaderKeyRenewed += () =>
        {
            _engine.InvalidateMappingCache();
            _engine.SyncSoon();
            _engine.HeartbeatSoon();
        };
        ManagerConsole.LockRequested += LockToKiosk;
        ManagerConsole.ExitRequested += ExitApplication;
        ManagerConsole.HeaderDragRequested += OnConsoleHeaderMouseDown;

        // ---- Engine events (raised on background threads) ----
        engine.FingerCaptured += () => Dispatcher.InvokeAsync(OnFingerCaptured);
        engine.FingerNotRecognized += () => Dispatcher.InvokeAsync(OnNotRecognized);
        engine.StaffSignInScanned += userId => Dispatcher.InvokeAsync(() => Login.SignInWithFingerprint(userId));
        engine.LoginFingerAtKiosk += userId => Dispatcher.InvokeAsync(() => OnLoginFingerAtKiosk(userId));
        engine.FingerRemoved += () => Dispatcher.InvokeAsync(() => Popups.NotifyFingerRemoved());
        engine.FingerPoorQuality += () => Dispatcher.InvokeAsync(() => Popups.ShowHint("Press a little firmer and keep your finger still."));
        engine.MatchOccurred += (userId, eventType, ts) => Dispatcher.InvokeAsync(() => OnClockedIn(userId, eventType, ts));
        engine.DuplicateScan += (userId, lastType, lastTs) => Dispatcher.InvokeAsync(() => OnDuplicate(userId, lastType, lastTs));
        engine.ChoiceRequired += request => Dispatcher.InvokeAsync(() => OnChoiceRequired(request));
        engine.ReturnedFromBreak += back => Dispatcher.InvokeAsync(() => OnReturnedFromBreak(back));
        engine.SyncStateChanged += () => Dispatcher.InvokeAsync(RefreshSync);
        engine.BranchDayChanged += () => Dispatcher.InvokeAsync(RefreshToday);   // steps made on the branch's other PC

        engine.DeviceReady += () => Dispatcher.InvokeAsync(() =>
        {
            var serial = _adapter.DeviceSerial;
            _readerConnected = true;
            Kiosk.SetDeviceConnected(true);
            UpdateStationLabel();
            Login.SetTerminalLabel(string.IsNullOrWhiteSpace(serial) ? "Attendance terminal" : $"Terminal {serial}");
            ManagerConsole.SetDeviceState(true, null);
        });

        engine.DeviceFault += message => Dispatcher.InvokeAsync(() =>
        {
            _readerConnected = false;
            Kiosk.SetDeviceConnected(false);
            ManagerConsole.SetDeviceState(false, message);
        });

        // ---- Idle auto-lock for the Back Office console ----
        PreviewMouseMove += (_, _) => Touch();
        PreviewMouseDown += (_, _) => Touch();
        PreviewKeyDown += (_, _) => Touch();

        _idleTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _idleTimer.Tick += (_, _) =>
        {
            var console = ManagerConsole.Visibility == Visibility.Visible;
            var manual = ManualCheckIn.Visibility == Visibility.Visible;
            if (!console && !manual) return;
            if ((console && ManagerConsole.IsBusy) || (manual && ManualCheckIn.IsBusy)) { Touch(); return; }
            if (DateTime.UtcNow - _lastActivityUtc > IdleLimit) LockToKiosk();
        };

        // ---- The figures on the home screen ----
        _recentTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _recentTimer.Tick += (_, _) => RefreshToday();
        _recentTimer.Start();

        // ---- Whether scans are reaching the server ----
        _syncTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _syncTimer.Tick += (_, _) =>
        {
            RefreshSync();
            // An automatic update waits while anyone is signing in or signed in.
            Config.UpdateGate.Report(Login.Visibility == Visibility.Visible
                || ManagerConsole.Visibility == Visibility.Visible
                || ManualCheckIn.Visibility == Visibility.Visible);
        };
        _syncTimer.Start();

        Loaded += (_, _) =>
        {
            Window_StateChanged(this, EventArgs.Empty);
            RefreshToday();
            RefreshSync();
        };

        // Which version this PC runs, in the title strip, so it can be checked at a glance (e.g. after an update).
        AppVersionText.Text = $"· v{Config.UpdateChecker.Current}";

        // New versions: asked about shortly after the app opens, then every few hours.
        _updateTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
        _updateTimer.Tick += async (_, _) => await OfferUpdateAsync();
        _updateTimer.Start();

#if DEBUG
        StartScanSimulator();
#endif
    }

    private void Touch() => _lastActivityUtc = DateTime.UtcNow;

    // ===== Updates =====

    private DispatcherTimer _updateTimer = null!;
    private bool _offeringUpdate;
    private static readonly TimeSpan UpdateCheckEvery = TimeSpan.FromHours(1);
    private static readonly TimeSpan UpdateAutoApprove = TimeSpan.FromMinutes(15);

    // Something that must not be cut off by the app closing: a person choosing at the reader, a fingerprint being
    // enrolled, damages or a manual check-in being saved.
    private bool BusyForUpdate => Popups.IsChoosing
        || (ManagerConsole.Visibility == Visibility.Visible && ManagerConsole.IsBusy)
        || (ManualCheckIn.Visibility == Visibility.Visible && ManualCheckIn.IsBusy);

    // A newer version has been published. It cannot be declined: the person at the PC ticks that they accept it and
    // presses OK, and if nobody does within 15 minutes it is approved automatically. The app then closes, the updater
    // installs the new version and opens the app again. Scans can go on while the card waits.
    private async Task OfferUpdateAsync()
    {
        if (_offeringUpdate) return;
        _offeringUpdate = true;
        _updateTimer.Stop();
        var next = UpdateCheckEvery;
        try
        {
            var update = await Config.UpdateChecker.CheckAsync(CancellationToken.None);
            if (update is null) return;

            if (Popups.IsChoosing)
            {
                next = TimeSpan.FromMinutes(1);   // someone is at the reader: show it once they are done
                return;
            }

            var approved = await Popups.ShowUpdateAsync(update.Version.ToString(), Config.UpdateChecker.Current.ToString(),
                Shorten(update.Notes, 900), UpdateDeadline(update.Version));

            // Approved (by OK or by time). Let anything in progress finish first, for at most 10 minutes more.
            var waitUntil = DateTime.UtcNow.AddMinutes(10);
            while (BusyForUpdate && DateTime.UtcNow < waitUntil) await Task.Delay(TimeSpan.FromSeconds(3));

            if (Config.UpdateChecker.RequestUpdateNow())
            {
                Popups.ShowMessage(PopupKind.Info, approved ? "Updating…" : "Updating automatically…",
                    $"Installing version {update.Version}. The app closes now and opens again by itself in about a minute.",
                    autoCloseSeconds: 4);
                await Task.Delay(TimeSpan.FromSeconds(4));
                _allowExit = true;
                Application.Current.Shutdown();
            }
            else
            {
                Popups.ShowMessage(PopupKind.Info, "The update is on its way",
                    $"Version {update.Version} installs by itself within the hour, while nobody is using the app, and then opens again.",
                    autoCloseSeconds: 8);
                next = TimeSpan.FromMinutes(30);
            }
        }
        finally
        {
            _offeringUpdate = false;
            _updateTimer.Interval = next;
            _updateTimer.Start();
        }
    }

    // The 15 minutes run from when this version was first shown on this PC: closing and reopening the app does not
    // start them again. Already past, it installs 30 seconds after the card shows.
    private static DateTime UpdateDeadline(Version version)
    {
        var file = Config.AppPaths.Data("update-deadline");
        try
        {
            var parts = System.IO.File.ReadAllText(file).Trim().Split('|');
            if (parts.Length == 2 && parts[0] == version.ToString()
                && DateTime.TryParse(parts[1], System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.RoundtripKind, out var saved))
            {
                var soonest = DateTime.UtcNow.AddSeconds(30);
                return saved.ToUniversalTime() < soonest ? soonest : saved.ToUniversalTime();
            }
        }
        catch (Exception)
        {
            // No note yet, or unreadable: start the 15 minutes now.
        }

        var deadline = DateTime.UtcNow + UpdateAutoApprove;
        try { System.IO.File.WriteAllText(file, $"{version}|{deadline:O}"); } catch (Exception) { }
        return deadline;
    }

    private static string Shorten(string text, int max) => text.Length <= max ? text : text[..max].TrimEnd() + "…";

    // ===== Window controls =====

    private void MinButton_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaxButton_Click(object sender, RoutedEventArgs e) => ToggleMaximize();

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();   // goes through OnClosing -> confirm

    private void ToggleMaximize() =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        if (MaxButton is null) return;

        var maximized = WindowState == WindowState.Maximized;
        MaxButton.Content = maximized ? "" : "";
        MaxButton.ToolTip = maximized ? "Restore down" : "Maximize";

        // A borderless window's maximized size is set to the monitor's working area in WndProc, so it never
        // hangs over the screen edges or covers the taskbar and needs no margin.
        RootGrid.Margin = new Thickness(0);
        FitToWindow();
    }

    private void Window_SizeChanged(object sender, SizeChangedEventArgs e) => FitToWindow();

    // The size every screen of the app is designed for. Below it everything is scaled down by the same
    // factor, so nothing overlaps, gets cut off or needs scrolling, whatever the screen size or DPI.
    private const double DesignWidth = 1200;
    private const double DesignHeight = 680;

    private double _fit = 1;

    private void FitToWindow()
    {
        if (FitScale is null || ActualWidth <= 0 || ActualHeight <= 0) return;
        var fit = Math.Min(1, Math.Min(ActualWidth / DesignWidth, ActualHeight / DesignHeight));
        if (Math.Abs(fit - _fit) < 0.001) return;
        _fit = fit;
        FitScale.ScaleX = fit;
        FitScale.ScaleY = fit;

        // "Display" text is fitted to the screen's pixels: the sharpest on ordinary 100% monitors, where "Ideal"
        // text looks soft. Scaled down to fit a small screen, Display text would be smudged, so Ideal is used then.
        TextOptions.SetTextFormattingMode(this, fit >= 0.999 ? TextFormattingMode.Display : TextFormattingMode.Ideal);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        System.Windows.Interop.HwndSource.FromHwnd(handle)?.AddHook(WndProc);
        FitRestoredSizeToScreen(handle);
    }

    // The restored (not maximized) window starts at 1366 x 768, or less on a smaller screen, centred on it.
    private void FitRestoredSizeToScreen(IntPtr handle)
    {
        var work = System.Windows.Forms.Screen.FromHandle(handle).WorkingArea;
        var dpi = VisualTreeHelper.GetDpi(this);
        var (workW, workH) = (work.Width / dpi.DpiScaleX, work.Height / dpi.DpiScaleY);
        Width = Math.Max(MinWidth, Math.Min(1366, workW * 0.9));
        Height = Math.Max(MinHeight, Math.Min(768, workH * 0.9));
        Left = work.Left / dpi.DpiScaleX + (workW - Width) / 2;
        Top = work.Top / dpi.DpiScaleY + (workH - Height) / 2;
    }

    private const int WM_GETMINMAXINFO = 0x0024;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct NativePoint { public int X; public int Y; }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public NativePoint Reserved, MaxSize, MaxPosition, MinTrackSize, MaxTrackSize;
    }

    // Maximized = exactly the working area of the monitor the window is on (taskbar left visible, on any
    // side), instead of the whole monitor plus the invisible border that a borderless WPF window gets.
    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WM_GETMINMAXINFO) return IntPtr.Zero;

        var screen = System.Windows.Forms.Screen.FromHandle(hwnd);
        var (bounds, work) = (screen.Bounds, screen.WorkingArea);
        var info = System.Runtime.InteropServices.Marshal.PtrToStructure<MinMaxInfo>(lParam);
        info.MaxPosition = new NativePoint { X = work.Left - bounds.Left, Y = work.Top - bounds.Top };
        info.MaxSize = new NativePoint { X = work.Width, Y = work.Height };
        info.MaxTrackSize = new NativePoint { X = Math.Max(info.MaxTrackSize.X, work.Width), Y = Math.Max(info.MaxTrackSize.Y, work.Height) };
        var dpi = VisualTreeHelper.GetDpi(this);
        info.MinTrackSize = new NativePoint { X = (int)(MinWidth * dpi.DpiScaleX), Y = (int)(MinHeight * dpi.DpiScaleY) };
        System.Runtime.InteropServices.Marshal.StructureToPtr(info, lParam, true);
        handled = true;
        return IntPtr.Zero;
    }

    // Drag the window by the strip along the top, on every screen.
    private void Window_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.GetPosition(this).Y > TitleStripHeight * _fit) return;

        var p = e.GetPosition(CaptionBar);
        if (p.X >= 0 && p.X <= CaptionBar.ActualWidth && p.Y >= 0 && p.Y <= CaptionBar.ActualHeight) return;

        BeginWindowDragOrToggle(e);
    }

    private void OnConsoleHeaderMouseDown(MouseButtonEventArgs e) => BeginWindowDragOrToggle(e);

    private void BeginWindowDragOrToggle(MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            e.Handled = true;
        }
        else if (WindowState == WindowState.Normal)
        {
            try { DragMove(); } catch (InvalidOperationException) { }
        }
    }

    // Close (X) and Alt+F4 both land here: ask first, so attendance capture is never stopped by accident.
    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowExit)
        {
            e.Cancel = true;
            Dispatcher.InvokeAsync(ConfirmExit);
        }
        base.OnClosing(e);
    }

    private async void ConfirmExit()
    {
        // A required update is waiting: closing the app is taken as accepting it.
        if (Popups.IsUpdateOpen)
        {
            Popups.ApproveUpdate();
            return;
        }

        if (_exitPromptOpen) return;
        _exitPromptOpen = true;
        try
        {
            var yes = await Popups.ConfirmAsync("Exit Dhwarsh Employee Management?",
                "Fingerprint attendance will stop on this computer until the app is started again.",
                "Yes, exit", dangerous: true);

            if (yes) ExitApplication();
        }
        finally
        {
            _exitPromptOpen = false;
        }
    }

    private void ExitApplication()
    {
        if (Popups.IsUpdateOpen)
        {
            Popups.ApproveUpdate();
            return;
        }

        _allowExit = true;
        System.Windows.Application.Current.Shutdown();
    }

    // ===== What each scan did (UI thread) =====

    // The home screen has its own scanner, so it shows the scanning there; anywhere else a pop-up does.
    private bool KioskShowing => Kiosk.Visibility == Visibility.Visible && Login.Visibility != Visibility.Visible;

    private void OnScanRequested()
    {
        if (_readerConnected && KioskShowing) Kiosk.PromptForFinger();
        else Popups.ShowScanPrompt(_readerConnected);
    }

    private void OnFingerCaptured()
    {
        if (KioskShowing && !Popups.IsChoosing)
        {
            Kiosk.ShowScanning();
            Popups.BeginScan(showCard: false);
        }
        else
        {
            Popups.BeginScan();
        }
    }

    private void KioskOutcome(bool recognised, string title, string? sub = null)
    {
        if (Kiosk.Visibility == Visibility.Visible) Kiosk.ShowScanOutcome(recognised, title, sub);
    }

    private void OnClockedIn(string terminalUserId, string eventType, DateTime timestampUtc)
    {
        var (name, detail) = Resolve(terminalUserId);
        KioskOutcome(true, $"Welcome, {PopupHost.FirstName(name)}", $"Checked in at {PopupHost.Clock(timestampUtc)}");
        Popups.ShowMessage(PopupKind.Success, $"Welcome, {name}",
            $"You checked in at {PopupHost.Clock(timestampUtc)}. Have a productive day!", detail);
        AfterRecorded(name, eventType, timestampUtc);
    }

    private void OnChoiceRequired(ScanChoiceRequest request)
    {
        var (name, detail) = Resolve(request.TerminalUserId);
        KioskOutcome(true, $"Hello, {PopupHost.FirstName(name)}", "Choose where you are going.");

        Popups.ShowChoice(name, detail, request.ScannedAtUtc, request.ClockedInAtUtc, request.ScannedAtUtc + AttendanceEngine.LunchAllowance,
            (choice, reason, minutes) => OnChoiceMade(request, name, choice, reason, minutes), request.LunchTaken);
    }

    private void OnChoiceMade(ScanChoiceRequest request, string name, ScanChoice choice, string? reason, int? minutes)
    {
        var first = PopupHost.FirstName(name);
        var at = request.ScannedAtUtc;

        switch (choice)
        {
            case ScanChoice.Lunch:
                if (_engine.ChooseLunch() is not { } due) return;
                Popups.ShowMessage(PopupKind.Success, $"Enjoy your lunch, {first}",
                    $"Your break started at {PopupHost.Clock(at)}. Scan your finger again when you return.",
                    $"Be back by {PopupHost.Clock(due)}. After that, the time you are late is recorded.", autoCloseSeconds: 7);
                AfterRecorded(name, "LUNCH_OUT", at);
                break;

            case ScanChoice.Temporary:
                if (_engine.ChooseTemporaryCheckout(reason!, minutes!.Value) is not { } back) return;
                Popups.ShowMessage(PopupKind.Success, $"Take care, {first}",
                    $"You are checked out from {PopupHost.Clock(at)} for {Duration(TimeSpan.FromMinutes(minutes.Value))}. Scan your finger again when you return.",
                    $"Expected back at {PopupHost.Clock(back)} today.", autoCloseSeconds: 7);
                AfterRecorded(name, "EMERGENCY_OUT", at);
                break;

            case ScanChoice.ClockOut:
                if (!_engine.ChooseClockOut()) return;
                Popups.ShowMessage(PopupKind.Success, $"Goodbye, {first}",
                    $"You checked out for the day at {PopupHost.Clock(at)}. Your day has been recorded. Rest well!");
                AfterRecorded(name, "CLOCK_OUT", at);
                break;

            default:
                _engine.CancelChoice();
                break;
        }
    }

    private void OnReturnedFromBreak(BreakReturn back)
    {
        var (name, _) = Resolve(back.TerminalUserId);
        var first = PopupHost.FirstName(name);
        var away = Duration(back.BackAtUtc - back.LeftAtUtc);
        KioskOutcome(true, $"Welcome back, {first}", $"Back at {PopupHost.Clock(back.BackAtUtc)}");

        if (!back.WasLunch)
        {
            // A temporary check-out is never counted as late, whatever time they said.
            Popups.ShowMessage(PopupKind.Success, $"Welcome back, {first}", $"You were out for {away}. You are back at work.");
        }
        else if (back.ExpectedBackUtc is { } due && back.BackAtUtc > due)
        {
            var late = (int)Math.Ceiling((back.BackAtUtc - due).TotalMinutes);
            Popups.ShowMessage(PopupKind.Warning, $"Welcome back, {first}",
                $"Your lunch break lasted {away}. It was due to end at {PopupHost.Clock(due)}.",
                $"You are {late} minute{(late == 1 ? "" : "s")} late. This has been recorded.", autoCloseSeconds: 8);
        }
        else
        {
            Popups.ShowMessage(PopupKind.Success, $"Welcome back, {first}", $"Your lunch break lasted {away}. You are back on time.");
        }

        AfterRecorded(name, "BREAK_RETURN", back.BackAtUtc);
    }

    private void OnDuplicate(string terminalUserId, string lastEventType, DateTime lastTimestampUtc)
    {
        var (name, _) = Resolve(terminalUserId);
        KioskOutcome(true, "Already recorded", $"{PopupHost.FirstName(name)}, there's no need to scan again.");
        Popups.ShowMessage(PopupKind.Info, "Already recorded",
            $"{name}, you {PastTense(lastEventType)} at {PopupHost.Clock(lastTimestampUtc)}. There's no need to scan again.");
    }

    // The Branch Manager's (or Back Office's) own sign-in finger, placed at the attendance screen: they are not an
    // employee clocking in, so nothing is recorded; their sign-in opens and the finger signs them straight in.
    private void OnLoginFingerAtKiosk(string terminalUserId)
    {
        if (Login.Visibility == Visibility.Visible)
        {
            Login.SignInWithFingerprint(terminalUserId);
            return;
        }
        if (!KioskShowing) return;   // someone is already signed in on the console

        Popups.CloseDialogs();
        KioskOutcome(true, "Staff sign-in", "Checking your fingerprint…");
        ShowLogin();
        Login.SignInWithFingerprint(terminalUserId);
    }

    private void OnNotRecognized()
    {
        // On the sign-in screen the finger was someone signing in: tell them there, not with the kiosk pop-up.
        if (Login.Visibility == Visibility.Visible)
        {
            Login.FingerprintNotRecognized();
            return;
        }

        KioskOutcome(false, "Fingerprint not recognized", "Lift your finger, then place it again.");
        Popups.ShowMessage(PopupKind.Warning, "Fingerprint not recognized",
            "We couldn't match that fingerprint. If this keeps happening, please see the Back Office.",
            "Lift your finger, then place it again.", autoCloseSeconds: 8, closeText: "Try again");
    }

    private void AfterRecorded(string name, string eventType, DateTime timestampUtc)
    {
        RefreshToday();
        if (ManagerConsole.Visibility == Visibility.Visible)
            ManagerConsole.NotifyClockEvent(name, eventType, timestampUtc);
    }

    private static string PastTense(string eventType) => eventType switch
    {
        "CLOCK_IN" => "checked in",
        "CLOCK_OUT" => "checked out for the day",
        "LUNCH_OUT" => "went for lunch",
        "EMERGENCY_OUT" => "checked out temporarily",
        _ => "came back",
    };

    private static string Duration(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes:00}m" : $"{Math.Max(1, (int)Math.Round(t.TotalMinutes))} minutes";
    }

    private (string Name, string? Detail) Resolve(string terminalUserId)
    {
        var employee = _store.GetEmployee(terminalUserId);
        if (employee is null)
            return (FallbackName(terminalUserId), "Your name will appear once this computer has synced.");

        var parts = new[] { employee.Position, employee.EmployeeNumber }
            .Where(s => !string.IsNullOrWhiteSpace(s));
        return (employee.FullName, string.Join(" • ", parts));
    }

    internal static string FallbackName(string terminalUserId) =>
        terminalUserId.StartsWith("emp-", StringComparison.Ordinal)
            ? $"Employee #{terminalUserId[4..]}"
            : terminalUserId;

    // ===== The home screen's figures =====

    private static readonly (string Bg, string Fg)[] AvatarPalette =
    {
        ("#D2E4FF", "#005592"), ("#E5F4E2", "#2E7D24"), ("#FFF4D6", "#8A5F00"), ("#FFE3D1", "#B4530F"), ("#E6F0F8", "#0B2A45"),
    };

    private static (Brush Bg, Brush Fg) AvatarFor(string key)
    {
        var (bg, fg) = AvatarPalette[key.Sum(c => (int)c) % AvatarPalette.Length];
        var converter = new BrushConverter();
        return ((Brush)converter.ConvertFromString(bg)!, (Brush)converter.ConvertFromString(fg)!);
    }

    private static string EventName(string eventType) => eventType switch
    {
        "CLOCK_IN" => "Checked in",
        "CLOCK_OUT" => "Checked out for the day",
        "LUNCH_OUT" => "Went for lunch",
        "EMERGENCY_OUT" => "Temporary check-out",
        _ => "Came back",
    };

    // A temporary check-out also shows how long they said they need.
    private static string EventName(string eventType, DateTime timestampUtc, DateTime? expectedBackUtc) =>
        eventType == "EMERGENCY_OUT" && expectedBackUtc is { } back && back > timestampUtc
            ? $"Temporary check-out ({Duration(back - timestampUtc)})"
            : EventName(eventType);

    private static string ActivityLine(AttendanceLogEntry entry) =>
        $"{EventName(entry.EventType, entry.TimestampUtc, entry.ExpectedBackUtc)}  •  {PopupHost.Clock(entry.TimestampUtc)}";

    private List<AttendanceLogEntry> TodayLog()
    {
        // Only the branch's current staff: this PC's log can hold scans from before it moved branch.
        var staff = _store.GetAllEmployees().Select(e => e.TerminalUserId).ToHashSet();
        return _store.GetTodayLog().Where(l => staff.Contains(l.TerminalUserId)).ToList();   // oldest first
    }

    private void RefreshToday()
    {
        try
        {
            var log = TodayLog();

            RecentScan Row(AttendanceLogEntry l)
            {
                var (bg, fg) = AvatarFor(l.TerminalUserId);
                var name = Resolve(l.TerminalUserId).Name;
                if (StaffRoles.LabelForTerminal(l.TerminalUserId) is { } label) name = $"{name} ({label})";
                return new RecentScan(name, ActivityLine(l), bg, fg);
            }

            var latest = log.GroupBy(l => l.TerminalUserId).Select(g => g.OrderBy(x => x.TimestampUtc).Last()).ToList();
            var atWork = latest.Where(x => x.EventType is "CLOCK_IN" or "BREAK_RETURN").OrderByDescending(x => x.TimestampUtc).ToList();

            Kiosk.SetToday(
                log.AsEnumerable().Reverse().Take(4).Select(Row).ToList(),
                new KioskToday(atWork.Count, latest.Count(x => x.EventType is "LUNCH_OUT" or "EMERGENCY_OUT"),
                    latest.Count(x => x.EventType == "CLOCK_OUT"), atWork.Select(Row).ToList()));

            Kiosk.SetBranchName(_store.GetAllEmployees().Select(e => e.BranchName).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)));
        }
        catch (Exception)
        {
            // These figures are a convenience; never let them disturb clock-in.
        }
    }

    private void ShowTodayList()
    {
        var rows = TodayLog().AsEnumerable().Reverse().Select(l =>
        {
            var (bg, fg) = AvatarFor(l.TerminalUserId);
            var name = Resolve(l.TerminalUserId).Name;
            if (StaffRoles.LabelForTerminal(l.TerminalUserId) is { } label) name = $"{name} ({label})";
            var line = ActivityLine(l).Split("  •  ");
            var reason = string.IsNullOrWhiteSpace(l.Reason) ? line[0] : $"{line[0]}: {l.Reason}";
            return new PopupListRow(name, PopupHost.Initials(name), reason, line[1], bg, fg);
        }).ToList();

        Popups.ShowList("Today's activity", "Every scan on this reader today, newest first.", rows, "No scans yet today.");
    }

    private void ShowHowItWorks() =>
        Popups.ShowMessage(PopupKind.Info, "How it works",
            "In the morning: scan your finger to check in. You must check in first.\n\n" +
            "During the day: scan, then choose a lunch break (30 minutes) or a temporary check-out (give a reason and type how many minutes you need).\n\n" +
            "Coming back: scan again. Only a lunch break can be recorded as late.\n\n" +
            "End of the day: scan, then choose \"Check out for the day\".\n\n" +
            "No internet? Keep scanning. Every scan is saved on this computer and sent automatically when the connection is back.\n\n" +
            "Reader not working? Your Branch Manager can sign in under \"Staff login\" and check you in under \"Manual check-in\". Only a Branch Manager can do this.",
            autoCloseSeconds: 0);

    // ===== Sync status =====

    private sealed record SyncState(SyncTone Tone, string Pill, string Title, string Body);

    private SyncState CurrentSyncState(int waiting, int rejected)
    {
        string Scans(int n) => n == 1 ? "1 scan" : $"{n} scans";

        if (_apiClient.Identity is null)
        {
            return new SyncState(SyncTone.Warning, "Not activated", "This computer is not activated yet",
                "Scans are saved on this computer, but can't be sent until a Back Office signs in once here to register the reader with its branch.");
        }

        if (_engine.ServerReachable == false)
        {
            return new SyncState(SyncTone.Warning, waiting > 0 ? $"Offline · {waiting} saved" : "Offline", "Working offline",
                "Can't reach the server. Scanning still works: " +
                (waiting > 0 ? $"{Scans(waiting)} are saved on this computer and " : "every scan is saved on this computer and ") +
                "will be sent automatically as soon as the internet is back.");
        }

        if (rejected > 0)
        {
            return new SyncState(SyncTone.Problem, $"{rejected} not accepted", $"{Scans(rejected)} not accepted",
                "The server refused these, so they are not in the attendance on the web. The reason is under each one. " +
                "Please tell the Back Office or an administrator, who can correct the attendance on the web.");
        }

        if (waiting > 0)
        {
            return new SyncState(SyncTone.Busy, $"Sending {waiting}…", "Sending scans",
                $"{Scans(waiting)} on {(waiting == 1 ? "its" : "their")} way to the server. This usually takes a few seconds.");
        }

        if (_engine.ServerReachable is null)
        {
            return new SyncState(SyncTone.Busy, "Checking…", "Checking the connection", "Contacting the server. Scanning works either way.");
        }

        return new SyncState(SyncTone.Good, "All synced", "All scans synced",
            "Every scan on this computer has reached the server and shows in the attendance on the web.");
    }

    private void RefreshSync()
    {
        try
        {
            var waiting = _engine.PendingSyncCount;
            var rejected = _engine.RejectedSyncCount;
            var state = CurrentSyncState(waiting, rejected);
            Kiosk.SetSyncStatus(state.Tone, state.Pill);
            if (Popups.IsSyncOpen) Popups.UpdateSync(BuildSyncOverview(state, waiting, rejected));
        }
        catch (Exception)
        {
            // The sync display is a convenience; never let it disturb clock-in.
        }
    }

    private void ShowSyncStatus()
    {
        try
        {
            var waiting = _engine.PendingSyncCount;
            var rejected = _engine.RejectedSyncCount;
            Popups.ShowSync(BuildSyncOverview(CurrentSyncState(waiting, rejected), waiting, rejected), () =>
            {
                _engine.InvalidateMappingCache();
                _engine.SyncSoon();
            });
        }
        catch (Exception ex)
        {
            Popups.ShowMessage(PopupKind.Error, "Sync status unavailable", ex.Message, autoCloseSeconds: 0);
        }
    }

    private SyncOverview BuildSyncOverview(SyncState state, int waiting, int rejected)
    {
        var resolve = new BrushConverter();
        Brush B(string hex) => (Brush)resolve.ConvertFromString(hex)!;

        SyncScanRow Row(QueuedEvent e, string note, Brush noteFg, Brush rowBg)
        {
            var (bg, fg) = AvatarFor(e.TerminalUserId);
            var at = e.Timestamp.ToUniversalTime();
            var local = at.ToLocalTime();
            var when = local.Date == DateTime.Today ? PopupHost.Clock(at) : local.ToString("d MMM, h:mm tt", System.Globalization.CultureInfo.InvariantCulture);
            return new SyncScanRow(Resolve(e.TerminalUserId).Name, EventName(e.EventType, at, e.ExpectedBackUtc), when, note, noteFg, rowBg, bg, fg);
        }

        var rejectedRows = _engine.GetRejectedScans()
            .Select(e => Row(e, $"Reason: {FriendlyMessages.Translate(e.LastError)}", B("#BA1A1A"), B("#FFF1EF")))
            .ToList();

        var offline = _engine.ServerReachable == false;
        var waitingRows = _engine.GetUnsentScans()
            .Select(e => Row(e,
                offline ? "Saved on this computer. Sends when the internet is back."
                : e.Attempts > 0 && !string.IsNullOrWhiteSpace(e.LastError) ? $"Will try again: {FriendlyMessages.Translate(e.LastError)}"
                : _apiClient.Identity is null ? "Saved. Sends once this computer is activated."
                : "Sending now.",
                B(e.Attempts > 0 ? "#8A5F00" : "#414751"), B("#F6FAFE")))
            .ToList();

        var last = _engine.LastSyncSuccessUtc is { } t
            ? (t.ToLocalTime().Date == DateTime.Today ? PopupHost.Clock(t) : t.ToLocalTime().ToString("d MMM", System.Globalization.CultureInfo.InvariantCulture))
            : "Not this session";

        return new SyncOverview(state.Tone, state.Title, state.Body, waiting, rejected, last, rejectedRows, waitingRows);
    }

    // ===== Surface switching =====

    private void ShowLogin()
    {
        Login.Reset(LoginPurpose.BackOffice);
        OfferFingerprintSignIn();
        Login.Visibility = Visibility.Visible;
    }

    // The reader does not have to work for this: it is the fallback for when it doesn't. When it does work, the
    // Branch Manager can simply place a finger and go straight to the list.
    private void ShowManualCheckInLogin()
    {
        Login.Reset(LoginPurpose.ManualCheckIn);
        OfferFingerprintSignIn();
        Login.Visibility = Visibility.Visible;
    }

    // Only on an activated PC with a working reader; a new PC is activated by a Back Office password sign-in.
    private void OfferFingerprintSignIn()
    {
        var available = _readerConnected && _apiClient.Identity is not null;
        Login.SetFingerprintAvailable(available);
        if (available) _engine.BeginStaffSignInCapture();
        else _engine.CancelStaffSignInCapture();
    }

    private void HideLogin()
    {
        _engine.CancelStaffSignInCapture();
        Login.Visibility = Visibility.Collapsed;
    }

    // Until a Back Office has signed in once this reader belongs to no branch, so scans can't reach the server.
    private void UpdateStationLabel()
    {
        var serial = _adapter.DeviceSerial;
        var label = string.IsNullOrWhiteSpace(serial) ? "Biometric terminal" : $"Reader {serial}";
        Kiosk.SetStationLabel(_apiClient.Identity is null ? "Staff sign-in needed to activate" : label);
    }

    private void OnLoginSucceeded(AuthResponse session)
    {
        HideLogin();
        UpdateStationLabel();
        if (Login.Purpose == LoginPurpose.ManualCheckIn)
        {
            ManualCheckIn.StartSession(session);
            ManualCheckIn.Visibility = Visibility.Visible;
        }
        else
        {
            ManagerConsole.StartSession(session);
            ManagerConsole.Visibility = Visibility.Visible;
        }
        Kiosk.Visibility = Visibility.Collapsed;

        Touch();
        _idleTimer.Start();
    }

    // From the Branch Manager's manual check-in back to the console, still signed in.
    private void BackToConsole()
    {
        ManualCheckIn.EndSession();
        ManualCheckIn.Visibility = Visibility.Collapsed;
        ManagerConsole.Visibility = Visibility.Visible;
        RefreshToday();
        Touch();
    }

    private void LockToKiosk()
    {
        _idleTimer.Stop();
        Popups.CloseDialogs();
        ManagerConsole.EndSession();
        ManagerConsole.Visibility = Visibility.Collapsed;
        if (ManualCheckIn.Visibility == Visibility.Visible) ManualCheckIn.EndSession();
        ManualCheckIn.Visibility = Visibility.Collapsed;

        Kiosk.Visibility = Visibility.Visible;
        RefreshToday();   // picks up any names the Back Office session just loaded

        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Maximized;
        Activate();
    }

#if DEBUG
    // Test builds only: put an employee's terminal id in sim-scan.txt and it acts as that person's finger.
    // Lets the whole path be checked, from scan to server, on a PC with no finger on the reader.
    private void StartScanSimulator()
    {
        var file = System.IO.Path.Combine(AppContext.BaseDirectory, "sim-scan.txt");
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        timer.Tick += (_, _) =>
        {
            string id;
            try
            {
                if (!System.IO.File.Exists(file)) return;
                id = System.IO.File.ReadAllText(file).Trim();
                System.IO.File.Delete(file);
            }
            catch (System.IO.IOException)
            {
                return;   // still being written; the next tick reads it
            }
            if (id.StartsWith("page:", StringComparison.Ordinal)) ManagerConsole.TestSelectPage(id[5..]);
            else if (id.Length > 0) _engine.SimulateScan(id);
        };
        timer.Start();
    }
#endif
}
