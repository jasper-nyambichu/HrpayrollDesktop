using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using HrpayrollDesktop.Config;
using HrpayrollDesktop.Local;
using HrpayrollDesktop.OfflineQueue;
using HrpayrollDesktop.Sync;
using HrpayrollDesktop.Terminal;

namespace HrpayrollDesktop;

public class AttendanceEngine : BackgroundService
{
    private const int QueueDepthWarningThreshold = 200;

    // The reader is polled quickly so a finger is noticed (and lifts are detected) promptly.
    private static readonly TimeSpan CapturePollInterval = TimeSpan.FromMilliseconds(200);

    // Someone who lifts and scans again within this window sees "already recorded"
    // instead of accidentally flipping CLOCK_IN to CLOCK_OUT.
    private static readonly TimeSpan ScanCooldown = TimeSpan.FromSeconds(30);

    // Someone out on lunch or a temporary check-out may come straight back (forgot something, errand
    // cancelled): their return is read after this short pause instead of the 30 seconds.
    private static readonly TimeSpan ReturnCooldown = TimeSpan.FromSeconds(5);

    /// <summary>The same finger again too soon after the last step: "already recorded", nothing new.</summary>
    private static bool IsRepeatScan(TerminalEvent evt, AttendanceLogEntry? last)
    {
        if (last is null) return false;
        var since = evt.Timestamp - last.TimestampUtc;
        var onBreak = last.EventType is "LUNCH_OUT" or "EMERGENCY_OUT";
        return since < (onBreak ? ReturnCooldown : ScanCooldown);
    }

    // Time allowed for lunch. The server applies the same limit when it records who came back late.
    public static readonly TimeSpan LunchAllowance = TimeSpan.FromMinutes(30);

    // How often the kiosk refreshes employee names, mappings and fingerprints from the server (also a
    // "device online" heartbeat). This is also the longest someone moved here waits to be recognised.
    private static readonly TimeSpan MappingRefreshInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan OfflineRetryInterval = TimeSpan.FromSeconds(5);

    // How often a missing reader is looked for, so plugging it in (or back in) needs no restart.
    private static readonly TimeSpan ReaderRetryInterval = TimeSpan.FromSeconds(5);

    private readonly ILogger<AttendanceEngine> _logger;
    private readonly ITerminalAdapter _terminalAdapter;
    private readonly OfflineQueueStore _queueStore;
    private readonly LocalAttendanceStore _localStore;
    private readonly BackendApiClient _apiClient;
    private readonly AgentSettings _settings;

    private DateTime _lastMappingAttemptUtc = DateTime.MinValue;

    // ----- One branch, several PCs -----
    // Each scan is decided from the branch's whole day: what the server has (from every PC of the branch and the
    // manual check-ins) merged with this PC's own scans, including any not sent yet. So someone who checked in on
    // Back Office PC 1 can go for lunch, a temporary check-out or check out on PC 2, and nothing is recorded twice.
    private static readonly TimeSpan BranchDayFreshFor = TimeSpan.FromMilliseconds(500); // only a refresh this recent is reused
    // Most a scan waits for the server's view of the branch's day (steps made on the other PCs). Long enough for a slow
    // connection, so a person out on a break from another PC is recognised as returning; offline it returns at once.
    private static readonly TimeSpan BranchDayScanWait = TimeSpan.FromSeconds(4);
    private DateTime _branchDayFetchedUtc = DateTime.MinValue;
    private readonly SemaphoreSlim _branchDayGate = new(1, 1);

    public event Action<string, string, DateTime>? MatchOccurred;   // terminalUserId, eventType, timestampUtc
    public event Action<string, string, DateTime>? DuplicateScan;   // terminalUserId, lastEventType, lastTimestampUtc
    public event Action<ScanChoiceRequest>? ChoiceRequired;         // someone at work scanned: lunch, temporary check-out or clock out?
    public event Action<BreakReturn>? ReturnedFromBreak;             // someone out on a break scanned back in
    public event Action? FingerCaptured;
    public event Action? FingerNotRecognized;
    public event Action? FingerRemoved;
    public event Action? FingerPoorQuality;
    public event Action<string>? DeviceFault;
    public event Action? DeviceReady;

    // Back Office consent capture: while armed, the next matched finger answers a damage instead of clocking in/out.
    public event Action<ConsentScan>? ConsentScanned;
    public event Action<string>? StaffSignInScanned;               // terminalUserId of the finger placed on the sign-in screen
    public event Action<string>? LoginFingerAtKiosk;               // a login's own sign-in finger ("staff-…") placed outside the sign-in screen

    public bool DeviceConnected { get; private set; }

    /// <summary>Scans still on their way to the server.</summary>
    public int PendingSyncCount => _queueStore.GetPendingCount();

    /// <summary>Scans the server refused for a business reason (see the rejected list).</summary>
    public int RejectedSyncCount => _queueStore.GetRejectedCount();

    public HashSet<string> GetUnsentEventIds() => _queueStore.GetUnsentEventIds();

    public DateTime? LastSyncSuccessUtc { get; private set; }
    public string? LastSyncError { get; private set; }

    /// <summary>True once the server has answered, false while it can't be reached, null until it has been tried.</summary>
    public bool? ServerReachable { get; private set; }

    /// <summary>Raised after every sync attempt, so screens showing the sync state can refresh straight away.</summary>
    public event Action? SyncStateChanged;

    /// <summary>Raised when the branch's day changed on the server (a step on another PC, a manual check-in).</summary>
    public event Action? BranchDayChanged;
    private string _branchDaySignature = string.Empty;

    /// <summary>Scans still on their way to the server, oldest first.</summary>
    public List<QueuedEvent> GetUnsentScans() => _queueStore.GetAllPending();

    /// <summary>Scans the server refused, newest first, with the reason it gave.</summary>
    public List<QueuedEvent> GetRejectedScans() => _queueStore.GetRejected();

    // Lets the sync loop run now instead of waiting out its interval.
    private readonly SemaphoreSlim _syncWake = new(0, 1);

    /// <summary>Sends waiting scans now: after a scan, when the network comes back, or when someone asks.</summary>
    public void SyncSoon()
    {
        try
        {
            if (_syncWake.CurrentCount == 0) _syncWake.Release();
        }
        catch (SemaphoreFullException)
        {
            // Already due to run.
        }
    }

    /// <summary>
    /// Removes everything this PC kept for its previous set-up (key, branch names, scan log, waiting scans,
    /// fingerprints) while the app is running, and starts again empty, as a new PC. Used when the server says the
    /// saved key isn't one of its own.
    /// </summary>
    public void ResetLocalState()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();   // release the database files so they can be deleted
        HrpayrollDesktop.Config.LocalDataGuard.ClearNow(_apiClient.ServerAddress);
        _apiClient.ClearDeviceCredentials();
        _queueStore.Initialize();
        _localStore.Initialize();
        _branchDayFetchedUtc = DateTime.MinValue;
        _branchDaySignature = string.Empty;
        LastSyncError = null;
        InvalidateMappingCache();
        _logger.LogWarning("Cleared another set-up's local data; this PC starts again as a new PC.");
    }

    /// <summary>Forces the next sync cycle to immediately re-fetch employee mappings from the server.</summary>
    public void InvalidateMappingCache() => _lastMappingAttemptUtc = DateTime.MinValue;

    private readonly object _choiceLock = new();
    private TerminalEvent? _pendingChoice;

    private readonly object _consentLock = new();
    private long? _consentDamageId;
    private string? _consentTerminalUserId;

    private volatile bool _staffSignInArmed;

    /// <summary>
    /// While the sign-in screen is open, a recognised finger signs the Branch Manager or Back Office in instead of
    /// being recorded as attendance. Disarmed when the screen closes.
    /// </summary>
    public void BeginStaffSignInCapture() => _staffSignInArmed = true;

    public void CancelStaffSignInCapture() => _staffSignInArmed = false;

    /// <summary>True while the reader is waiting for an employee to agree to a damage.</summary>
    public bool IsConsentCaptureActive
    {
        get { lock (_consentLock) return _consentDamageId is not null; }
    }

    /// <summary>
    /// Arms the reader for one damage. Until a matching scan arrives (or the capture is cancelled) scans are NOT
    /// recorded as clock-ins/outs, so agreeing to a damage can never clock anyone in by accident.
    /// </summary>
    public void BeginConsentCapture(long damageId, string expectedTerminalUserId)
    {
        lock (_consentLock)
        {
            _consentDamageId = damageId;
            _consentTerminalUserId = expectedTerminalUserId;
        }
    }

    public void CancelConsentCapture()
    {
        lock (_consentLock)
        {
            _consentDamageId = null;
            _consentTerminalUserId = null;
        }
    }

    public AttendanceEngine(
        ILogger<AttendanceEngine> logger,
        ITerminalAdapter terminalAdapter,
        OfflineQueueStore queueStore,
        LocalAttendanceStore localStore,
        BackendApiClient apiClient,
        IOptions<AgentSettings> settings)
    {
        _logger = logger;
        _terminalAdapter = terminalAdapter;
        _queueStore = queueStore;
        _localStore = localStore;
        _apiClient = apiClient;
        _settings = settings.Value;

        _terminalAdapter.FingerCaptured += () => FingerCaptured?.Invoke();
        _terminalAdapter.FingerNotRecognized += () => FingerNotRecognized?.Invoke();
        _terminalAdapter.FingerRemoved += () => FingerRemoved?.Invoke();
        _terminalAdapter.FingerPoorQuality += () => FingerPoorQuality?.Invoke();

        // Back online: send what was saved while offline without waiting for the next interval. Availability only
        // changes when a cable or Wi-Fi comes back; an address change also covers the VPN (Tailscale) reconnecting.
        NetworkChange.NetworkAvailabilityChanged += (_, e) =>
        {
            if (!e.IsAvailable) return;
            InvalidateMappingCache();
            SyncSoon();
        };
        NetworkChange.NetworkAddressChanged += (_, _) => SyncSoon();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _queueStore.Initialize();
        _localStore.Initialize();

        var readerLoop = RunReaderLoopAsync(stoppingToken);
        var syncLoop = RunSyncLoopAsync(stoppingToken);
        var heartbeatLoop = RunHeartbeatLoopAsync(stoppingToken);

        await Task.WhenAll(readerLoop, syncLoop, heartbeatLoop);
    }

    // ----- Heartbeat: the web sees whether this PC is up and its reader plugged in -----

    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromMinutes(1);
    private static readonly string AppVersion =
        typeof(AttendanceEngine).Assembly.GetName().Version?.ToString(3) ?? "unknown";
    private readonly SemaphoreSlim _heartbeatWake = new(0, 1);

    /// <summary>Reports straight away instead of at the next minute, e.g. when the reader is plugged in or out.</summary>
    public void HeartbeatSoon()
    {
        try { if (_heartbeatWake.CurrentCount == 0) _heartbeatWake.Release(); }
        catch (SemaphoreFullException) { }
    }

    private async Task RunHeartbeatLoopAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _apiClient.SendHeartbeatAsync(DeviceConnected, AppVersion, _queueStore.GetPendingCount(), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogDebug("Heartbeat skipped: {Reason}", ex.Message);
            }

            try { await _heartbeatWake.WaitAsync(HeartbeatInterval, stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    // Keeps looking for the reader until it is plugged in, reads it while it answers, and looks again if it is
    // unplugged. Saved scans keep syncing meanwhile, and the manual check-in list works without the reader.
    private async Task RunReaderLoopAsync(CancellationToken stoppingToken)
    {
        var faultShown = false;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _terminalAdapter.ConnectAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                DeviceConnected = false;
                if (!faultShown)
                {
                    _logger.LogWarning(ex, "Fingerprint reader not available; looking for it every {Seconds}s.", ReaderRetryInterval.TotalSeconds);
                    DeviceFault?.Invoke(ex.Message);
                    faultShown = true;
                    HeartbeatSoon();   // the web shows the reader as unplugged straight away
                }

                if (!await DelayAsync(ReaderRetryInterval, stoppingToken)) return;
                continue;
            }

            faultShown = false;
            DeviceConnected = true;
            DeviceReady?.Invoke();
            InvalidateMappingCache();   // load this branch's fingerprints into the reader straight away
            SyncSoon();
            HeartbeatSoon();

            await RunPollingLoopAsync(stoppingToken);
            if (stoppingToken.IsCancellationRequested) return;

            DeviceConnected = false;
            _logger.LogWarning("The fingerprint reader stopped answering; it will be reopened when it is back.");
            DeviceFault?.Invoke("The fingerprint reader was disconnected. Plug it back in and it reconnects by itself.");
            faultShown = true;
            HeartbeatSoon();
            if (!await DelayAsync(ReaderRetryInterval, stoppingToken)) return;
        }
    }

    private static async Task<bool> DelayAsync(TimeSpan delay, CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(delay, stoppingToken);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    // Returns when the reader has been lost, or when the app is closing.
    private async Task RunPollingLoopAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            if (_terminalAdapter.IsDeviceLost) return;

            try
            {
                await PollTerminalAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Unexpected error polling terminal; will retry next cycle.");
            }

            await Task.Delay(CapturePollInterval, stoppingToken);
        }
    }

    private async Task RunSyncLoopAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(_settings.SyncIntervalSeconds, 1));

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // Saved scans go first: after time offline, attendance must reach the server before anything
                // else, such as names and fingerprints, which can take a while to download.
                await SyncPendingAsync(stoppingToken);
                await RefreshBranchDayAsync(stoppingToken);
                await RefreshMappingsIfDueAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Unexpected error in sync loop; will retry next cycle.");
            }

            try { SyncStateChanged?.Invoke(); } catch (Exception ex) { _logger.LogDebug("A sync-state handler threw: {Reason}", ex.Message); }

            // While the server can't be reached, look again every few seconds, so scans saved offline are sent
            // within moments of the connection coming back.
            var wait = ServerReachable == false && _queueStore.GetPendingCount() > 0 ? OfflineRetryInterval : interval;
            await _syncWake.WaitAsync(wait, stoppingToken);
        }
    }

    private async Task PollTerminalAsync(CancellationToken stoppingToken)
    {
        var events = await _terminalAdapter.PollEventsAsync(stoppingToken);

        foreach (var evt in events)
        {
            // A Back Office consent capture is waiting: this scan answers the damage, not attendance.
            if (TryTakeConsentScan(evt)) continue;

            // The sign-in screen is open: this finger is someone signing in, not clocking in.
            if (_staffSignInArmed)
            {
                try { StaffSignInScanned?.Invoke(evt.TerminalUserId); }
                catch (Exception ex) { _logger.LogWarning(ex, "A sign-in handler threw; ignoring."); }
                continue;
            }

            // A Branch Manager's or Back Office's own sign-in finger (not an employee's): it is never attendance.
            // Placed on the reader at the attendance screen, it opens their sign-in.
            if (StaffRoles.IsLoginFinger(evt.TerminalUserId))
            {
                try { LoginFingerAtKiosk?.Invoke(evt.TerminalUserId); }
                catch (Exception ex) { _logger.LogWarning(ex, "A sign-in handler threw; ignoring."); }
                continue;
            }

            // The last person to scan is still choosing on screen. Nothing else is recorded until they finish.
            lock (_choiceLock)
            {
                if (_pendingChoice is not null) continue;
            }

            // What the branch's other PCs recorded, if it isn't already fresh. Offline, this returns at once.
            await RefreshBranchDayIfStaleAsync(stoppingToken);

            var last = _localStore.GetLastEventToday(evt.TerminalUserId);

            // Every touch gets exactly one visible outcome: success, already-recorded, or not-recognized.
            if (IsRepeatScan(evt, last))
            {
                DuplicateScan?.Invoke(evt.TerminalUserId, last!.EventType, last.TimestampUtc);
                continue;
            }

            HandleScan(evt, last);
        }
    }

    // What a scan means depends on where the person is: not in yet, at work, or out on a break.
    private void HandleScan(TerminalEvent evt, AttendanceLogEntry? last)
    {
        switch (last?.EventType)
        {
            case "CLOCK_IN":
            case "BREAK_RETURN":
                lock (_choiceLock)
                {
                    _pendingChoice = evt;
                }
                ChoiceRequired?.Invoke(new ScanChoiceRequest(evt.TerminalUserId, evt.Timestamp,
                    _localStore.GetLatestClockInToday(evt.TerminalUserId)?.TimestampUtc,
                    _localStore.HasEventToday(evt.TerminalUserId, "LUNCH_OUT")));
                break;

            case "LUNCH_OUT":
                // Back from lunch at any time: coming back early is fine. Only a return after the 30 minutes is
                // late, and the server records by how much (shown on the Admin dashboard).
                Record(evt, "BREAK_RETURN");
                ReturnedFromBreak?.Invoke(new BreakReturn(evt.TerminalUserId, WasLunch: true,
                    last.TimestampUtc, evt.Timestamp, last.ExpectedBackUtc ?? last.TimestampUtc + LunchAllowance));
                break;

            case "EMERGENCY_OUT":
                Record(evt, "BREAK_RETURN");
                ReturnedFromBreak?.Invoke(new BreakReturn(evt.TerminalUserId, last.EventType == "LUNCH_OUT",
                    last.TimestampUtc, evt.Timestamp, last.ExpectedBackUtc));
                break;

            default:   // no scan yet today, or they already left and have come back
                Record(evt, "CLOCK_IN");
                MatchOccurred?.Invoke(evt.TerminalUserId, "CLOCK_IN", evt.Timestamp);
                break;
        }
    }

    private void Record(TerminalEvent evt, string eventType, DateTime? expectedBackUtc = null, string? reason = null)
    {
        _queueStore.Enqueue(new QueuedEvent
        {
            EventId = evt.EventId,
            TerminalUserId = evt.TerminalUserId,
            Timestamp = evt.Timestamp,
            VerifyMethod = evt.VerifyMethod,
            EventType = eventType,
            ExpectedBackUtc = expectedBackUtc,
            Reason = reason,
        });

        _localStore.AppendLog(evt.EventId, evt.TerminalUserId, eventType, evt.Timestamp, expectedBackUtc, reason);

        _logger.LogInformation("Queued event {EventId} ({EventType})", evt.EventId, eventType);
        SyncSoon();   // online, the web sees the scan within seconds; offline, it simply stays saved
    }

    /// <summary>Goes to lunch from the moment of the scan. Returns when they are due back, or null if nothing was waiting.</summary>
    public DateTime? ChooseLunch()
    {
        var evt = TakePendingChoice();
        if (evt is null) return null;
        if (_localStore.HasEventToday(evt.TerminalUserId, "LUNCH_OUT")) return null;   // once a day

        var due = evt.Timestamp + LunchAllowance;
        Record(evt, "LUNCH_OUT", due);
        return due;
    }

    /// <summary>A temporary check-out, which is never counted as late. Returns false if nothing was waiting.</summary>
    /// <summary>
    /// A temporary check-out for the number of minutes the employee typed, counted from the scan, which is never
    /// counted as late. Returns when they are due back, or null if nothing was waiting.
    /// </summary>
    public DateTime? ChooseTemporaryCheckout(string reason, int minutes)
    {
        var evt = TakePendingChoice();
        if (evt is null) return null;

        var due = evt.Timestamp.ToUniversalTime().AddMinutes(minutes);
        Record(evt, "EMERGENCY_OUT", due, reason);
        return due;
    }

    /// <summary>Finishes the day. Returns false if nothing was waiting.</summary>
    public bool ChooseClockOut()
    {
        var evt = TakePendingChoice();
        if (evt is null) return false;

        Record(evt, "CLOCK_OUT");
        return true;
    }

    /// <summary>They walked away or pressed cancel, so the scan records nothing.</summary>
    public void CancelChoice() => TakePendingChoice();

    private TerminalEvent? TakePendingChoice()
    {
        lock (_choiceLock)
        {
            var evt = _pendingChoice;
            _pendingChoice = null;
            return evt;
        }
    }

#if DEBUG
    /// <summary>Test builds only: goes through exactly what a real finger does, without one.</summary>
    public async void SimulateScan(string terminalUserId)
    {
        FingerCaptured?.Invoke();
        var evt = new TerminalEvent($"sim-{Guid.NewGuid():N}", terminalUserId, DateTime.UtcNow, "FINGERPRINT");
        // Routed as a real finger is: consent, the sign-in screen, a login's own sign-in finger.
        if (TryTakeConsentScan(evt)) return;
        if (_staffSignInArmed) { StaffSignInScanned?.Invoke(terminalUserId); return; }
        if (StaffRoles.IsLoginFinger(terminalUserId)) { LoginFingerAtKiosk?.Invoke(terminalUserId); return; }
        lock (_choiceLock)
        {
            if (_pendingChoice is not null) return;
        }
        await RefreshBranchDayIfStaleAsync(CancellationToken.None);   // exactly as a real finger does
        var last = _localStore.GetLastEventToday(terminalUserId);
        if (IsRepeatScan(evt, last))
        {
            DuplicateScan?.Invoke(terminalUserId, last!.EventType, last.TimestampUtc);
            return;
        }
        HandleScan(evt, last);
    }
#endif

    private async Task RefreshBranchDayIfStaleAsync(CancellationToken stoppingToken)
    {
        if (DateTime.UtcNow - _branchDayFetchedUtc < BranchDayFreshFor) return;
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        wait.CancelAfter(BranchDayScanWait);
        try
        {
            // Waits for a refresh already under way rather than deciding from what it is replacing.
            await RefreshBranchDayAsync(wait.Token, waitForRunning: true);
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
        {
            // Too slow: decide from what this PC knows; the server still absorbs any repeated step.
        }
    }

    /// <summary>
    /// Brings today's steps from the server (every PC of this branch, and manual check-ins) into the local log.
    /// Returns false when the server couldn't be asked; the PC then decides from what it already has.
    /// </summary>
    public async Task<bool> RefreshBranchDayAsync(CancellationToken cancellationToken, bool waitForRunning = false)
    {
        if (_apiClient.Identity is null) return false;
        // One refresh at a time. A scan waits its turn and then asks again (a refresh already under way may
        // have asked before the other PC's step arrived); the background loop just skips.
        if (waitForRunning) await _branchDayGate.WaitAsync(cancellationToken);
        else if (!await _branchDayGate.WaitAsync(0, cancellationToken)) return false;
        try
        {
            List<DayEvent>? events;
            try
            {
                events = await _apiClient.GetDayEventsAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is HttpRequestException)
            {
                ServerReachable = false;
                return false;
            }
            if (events is null) return false;

            // The server names people by employee; this PC's log uses the reader's id for them.
            var idsByEmployee = _localStore.GetAllEmployees()
                .GroupBy(e => e.EmployeeId)
                .ToDictionary(g => g.Key, g => g.First().TerminalUserId);

            var entries = events
                .Select(e => new AttendanceLogEntry(
                    e.EventId,
                    e.TerminalUserId ?? (idsByEmployee.TryGetValue(e.EmployeeId, out var id) ? id : $"emp-{e.EmployeeId}"),
                    e.EventType,
                    DateTime.SpecifyKind(e.At, DateTimeKind.Utc),
                    e.ExpectedBackAt is { } back ? DateTime.SpecifyKind(back, DateTimeKind.Utc) : null,
                    e.Reason))
                .ToList();

            _localStore.ReplaceServerDay(entries, DateTime.Today.AddDays(-1).ToUniversalTime());
            _branchDayFetchedUtc = DateTime.UtcNow;
            ServerReachable = true;

            // Screens showing who is in (the kiosk's side panel) refresh only when something actually changed.
            var signature = string.Join("|", entries.Select(e => e.EventId));
            if (signature != _branchDaySignature)
            {
                _branchDaySignature = signature;
                try { BranchDayChanged?.Invoke(); } catch (Exception ex) { _logger.LogDebug("A branch-day handler threw: {Reason}", ex.Message); }
            }
            return true;
        }
        finally
        {
            _branchDayGate.Release();
        }
    }

    // Returns true when a consent capture was armed and the scan was handed to it.
    private bool TryTakeConsentScan(TerminalEvent evt)
    {
        long damageId;
        string expected;

        lock (_consentLock)
        {
            if (_consentDamageId is null || _consentTerminalUserId is null) return false;

            damageId = _consentDamageId.Value;
            expected = _consentTerminalUserId;

            // The right person ends the capture; someone else's finger leaves it armed for another try.
            if (evt.TerminalUserId == expected)
            {
                _consentDamageId = null;
                _consentTerminalUserId = null;
            }
        }

        try
        {
            ConsentScanned?.Invoke(new ConsentScan(
                damageId, expected, evt.TerminalUserId, evt.TerminalUserId == expected, evt.EventId, evt.Timestamp));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "A consent handler threw; ignoring.");
        }

        return true;
    }

    // Pulls "who is who" for this reader so the kiosk can greet people by name without a manager login.
    private async Task RefreshMappingsIfDueAsync(CancellationToken stoppingToken)
    {
        if (DateTime.UtcNow - _lastMappingAttemptUtc < MappingRefreshInterval) return;

        // On failure, try again in ~30s rather than waiting the full interval.
        _lastMappingAttemptUtc = DateTime.UtcNow - (MappingRefreshInterval - TimeSpan.FromSeconds(30));

        try
        {
            var mappings = await _apiClient.GetDeviceMappingsAsync(stoppingToken);
            if (mappings is null) return;
            ServerReachable = true;

            // Who is also the Branch Manager or Back Office, so the lists can say so.
            StaffRoles.Update(mappings.Select(m => (m.EmployeeId, m.StaffRole)));

            var entries = mappings
                .Where(m => !string.IsNullOrWhiteSpace(m.EmployeeName))
                .Select(m => new EmployeeDirectoryEntry(
                    m.TerminalUserId, m.EmployeeId, m.EmployeeName!, m.EmployeeNumber ?? string.Empty,
                    m.Position, m.BranchName))
                .ToList();

            if (entries.Count > 0)
                _localStore.UpsertEmployees(entries);

            _lastMappingAttemptUtc = DateTime.UtcNow;
            _logger.LogInformation("Refreshed {Count} employee mapping(s) from the server.", entries.Count);

            await SyncFingerprintsNowAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (ex is HttpRequestException or TaskCanceledException) ServerReachable = false;
            _logger.LogDebug("Mapping refresh skipped: {Reason}", ex.Message);
        }
    }

    /// <summary>
    /// Brings this reader in line with who works at its branch now: someone moved here is added, and someone
    /// moved away is removed. Returns false when the server couldn't be asked or the reader isn't open.
    /// </summary>
    public async Task<bool> SyncFingerprintsNowAsync(CancellationToken cancellationToken)
    {
        if (!DeviceConnected) return false;   // the local templates are only loaded once the reader is open

        var bundle = await _apiClient.GetFingerprintsAsync(cancellationToken);
        if (bundle is null) return false;

        var fingerprints = new List<ServerFingerprint>();
        foreach (var person in bundle.Templates.OrderBy(t => t.FingerSlot).GroupBy(t => t.TerminalUserId))
        {
            var first = person.First();   // the reader holds one finger per person
            try
            {
                fingerprints.Add(new ServerFingerprint(first.TerminalUserId, first.EmployeeId, Convert.FromBase64String(first.TemplateData)));
            }
            catch (FormatException)
            {
                _logger.LogWarning("Skipped an unreadable fingerprint for employee {EmployeeId}.", first.EmployeeId);
            }
        }

        // The sign-in fingers of this branch's Branch Manager / Back Office logins. A login that is deactivated, moved
        // or deleted drops out of this list, and its finger is then removed from this PC like a departed employee's.
        foreach (var staff in bundle.StaffTemplates ?? new List<StaffFingerprintItem>())
        {
            if (!StaffRoles.IsLoginFinger(staff.TerminalUserId)) continue;
            try
            {
                fingerprints.Add(new ServerFingerprint(staff.TerminalUserId, 0, Convert.FromBase64String(staff.TemplateData)));
            }
            catch (FormatException)
            {
                _logger.LogWarning("Skipped an unreadable sign-in fingerprint for login {UserId}.", staff.UserId);
            }
        }

        var summary = await _terminalAdapter.ApplyServerFingerprintsAsync(fingerprints, bundle.EmployeeIds, cancellationToken);
        _localStore.RemoveEmployeesNotIn(bundle.EmployeeIds);
        if (summary.Changed)
        {
            _logger.LogInformation("Fingerprints synced: {Added} added, {Updated} updated, {Removed} removed.",
                summary.Added, summary.Updated, summary.Removed);
        }
        return true;
    }

    private async Task SyncPendingAsync(CancellationToken stoppingToken)
    {
        var depth = _queueStore.GetPendingCount();
        if (depth >= QueueDepthWarningThreshold)
            _logger.LogWarning("Offline queue depth is {Depth} — this device may have been offline a long time.", depth);

        // Batch after batch until nothing is due, so a long offline backlog goes in one go, not 20 per interval.
        // Each pass makes progress: sent scans are removed, and failed ones wait out their back-off.
        for (var batch = _queueStore.GetPending(); batch.Count > 0; batch = _queueStore.GetPending())
        {
            if (!await SyncBatchAsync(batch, stoppingToken)) return;
        }
    }

    // False when sending has to stop for now (offline, or the server refuses this reader).
    private async Task<bool> SyncBatchAsync(List<QueuedEvent> batch, CancellationToken stoppingToken)
    {
        // Someone whose earlier scan failed just now: their later scans wait, so they reach the server in order.
        var heldBack = new HashSet<string>(StringComparer.Ordinal);

        foreach (var queued in batch)
        {
            if (heldBack.Contains(queued.TerminalUserId)) continue;
            SyncResult result;

            try
            {
                result = await _apiClient.SyncEventAsync(
                    queued.EventId, queued.TerminalUserId, queued.Timestamp, queued.VerifyMethod, queued.EventType,
                    queued.ExpectedBackUtc, queued.Reason, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return false;
            }
            catch (InvalidOperationException ex)
            {
                // This PC's reader hasn't been activated yet.
                LastSyncError = "This computer isn't activated yet. A Back Office or Branch Manager signing in here activates it; scans are kept until then.";
                _logger.LogDebug("Sync skipped: {Reason}", ex.Message);
                return false;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                // Offline / server unreachable: scans stay safely queued; stop this cycle, no penalty.
                ServerReachable = false;
                LastSyncError = "Can't reach the server — scans are saved and will sync automatically.";
                _logger.LogInformation("Server unreachable, will retry: {Reason}", ex.Message);
                return false;
            }
            catch (Exception ex)
            {
                _queueStore.MarkRetry(queued.Id, ex.Message);
                heldBack.Add(queued.TerminalUserId);
                _logger.LogWarning(ex, "Unexpected error syncing {EventId}, will retry with backoff", queued.EventId);
                continue;
            }

            ServerReachable = true;   // it answered, whatever it said

            if (result.Succeeded)
            {
                _queueStore.MarkSynced(queued.Id);
                LastSyncSuccessUtc = DateTime.UtcNow;
                LastSyncError = null;
                _logger.LogInformation("Synced event {EventId}", queued.EventId);
                continue;
            }

            if (result.ShouldPauseSync)
            {
                LastSyncError = result.StatusCode is 401 or 403
                    ? "The server no longer accepts this computer's reader, usually because it was set up on another computer. A Back Office or Branch Manager signing in here fixes it; scans are kept until then."
                    : "The server is temporarily unavailable — will retry.";
                _logger.LogWarning("Sync paused ({Status}): {Error}", result.StatusCode, result.Error);
                return false;
            }

            if (result.IsPermanentRejection)
            {
                _queueStore.MarkRejected(queued.Id, result.Error ?? "Rejected by server");
                _logger.LogWarning("Server rejected {EventId} permanently: {Error}", queued.EventId, result.Error);
                continue;
            }

            _queueStore.MarkRetry(queued.Id, result.Error ?? "Unknown error");
            heldBack.Add(queued.TerminalUserId);
            _logger.LogWarning("Sync failed for {EventId}, will retry with backoff: {Error}", queued.EventId, result.Error);
        }

        return true;
    }
}

/// <summary>Someone already at work scanned, so they choose what happens next on screen.</summary>
public sealed record ScanChoiceRequest(string TerminalUserId, DateTime ScannedAtUtc, DateTime? ClockedInAtUtc, bool LunchTaken = false);

/// <summary>Someone came back from lunch or a temporary check-out.</summary>
public sealed record BreakReturn(string TerminalUserId, bool WasLunch, DateTime LeftAtUtc, DateTime BackAtUtc, DateTime? ExpectedBackUtc);

/// <summary>One scan taken while a damage was waiting for the employee's consent.</summary>
public sealed record ConsentScan(
    long DamageId,
    string ExpectedTerminalUserId,
    string MatchedTerminalUserId,
    bool IsExpectedPerson,
    string EventId,
    DateTime TimestampUtc);