using System.Drawing;
using System.Globalization;
using System.IO;
using System.Windows.Forms;
using System.Windows.Threading;
using JazzCaptureCore;
using JazzCaptureCore.Archive;
using JazzCaptureCore.Consent;
using JazzCaptureCore.Delivery;
using JazzCaptureCore.Input;
using JazzCaptureCore.Localization;
using JazzCapture.Capture;
using JazzCapture.Interop;

namespace JazzCapture;

/// <summary>
/// The tray application: a <see cref="NotifyIcon"/> whose menu starts and stops capture, shows the
/// recording state and event count, opens local review, and quits (ANNEX-HOST section 6).
/// </summary>
/// <remarks>
/// <para>
/// The host owns every moving part for one capture — the engine, the input hooks, the foreground
/// tracker, the UI Automation worker, the coordinator, and the watchdog — and wires them together on
/// start and tears them down on stop. The foreground WinEvent hook is installed here, on the WPF UI
/// thread, because that is the thread whose dispatcher pumps messages.
/// </para>
/// <para>
/// Stopping disposes all of them. Only the engine outlives the capture, because local review reads
/// the committed archive from it and the Confirm / Reject decision still has to reach it.
/// </para>
/// <para>
/// The tray menu is built once and updated in place. The heartbeat refreshes the status line every
/// few seconds while recording, and rebuilding the strip there would dispose the menu the user
/// currently has open.
/// </para>
/// </remarks>
public sealed class TrayHost : IDisposable
{
    private static string IdleStatus => UiText.Get("Status_Idle");
    private static string IdleTooltip => UiText.Get("Tray_IdleTooltip");
    private static string RecoveryPendingMessage => UiText.Get("Tray_RecoveryPending");
    private const string RecordingFormatKey = "Tray_RecordingFormat";
    private const string ReArmFormatKey = "Tray_InputHookReArmedFormat";
    private static string DeclareLabelText => UiText.Format("Tray_DeclareLabelFormat", GlobalHotkey.DisplayName);
    private const string EndLabelFormatKey = "Tray_EndLabelFormat";
    private const string OpenLabelFormatKey = "Tray_OpenLabelFormat";
    private static string MarkSessionEndText => UiText.Get("Tray_MarkSessionEnd");
    private static string ExemptAppsText => UiText.Get("Tray_ExemptApps");
    private static string AddRunningAppText => UiText.Get("Tray_AddRunningApp");

    /// <summary>The pause reminder until the device policy says otherwise.</summary>
    internal const int DefaultPauseReminderMinutes = 30;

    private const string EnforcedEntryFormatKey = "Tray_EnforcedEntryFormat";

    private const string PauseReminderTitle = "Jazz Capture";
    private static string PauseReminderBody => UiText.Get("Tray_PauseReminderBody");

    /// <summary>
    /// The open-label line while the microphone is actually recording. It doubles as the microphone
    /// indicator, exactly as the macOS client's own label line does: the one place a user looks to
    /// see what this client thinks it is doing is also where they find out that a microphone is on.
    /// A separate indicator elsewhere in the menu could be true while this line said nothing.
    /// </summary>
    private const string NarratedLabelFormatKey = "Tray_NarratedLabelFormat";

    private const string HotkeyNeedsCaptureFormatKey = "Tray_HotkeyNeedsCaptureFormat";

    private Settings _settings;
    // #76: fixed for the life of the process -- set once from the parsed command line, at
    // construction -- unlike _settings, which TrayHost itself replaces in place. See
    // CurrentCaptureAtLaunch below for why the two are combined live rather than once here.
    private readonly bool _captureAtLaunchFromLaunchSwitch;
    // #60: fixed for the life of the process, exactly like _captureAtLaunchFromLaunchSwitch above --
    // read once by App.OnStartup and handed in at construction.
    //
    // _captureAtLaunchPolicyDetail is diagnostic only, and SettingsWindow does NOT use it to choose
    // which notice to show. Two review rounds went into getting that right, so it is worth stating
    // precisely what this field does and does not carry.
    //
    // CaptureAtLaunchPolicyStore.DecidingDetail mirrors Resolve's precedence rather than reporting
    // whichever rank happens to have a detail: a rank that decides Enabled ends the search and
    // yields null, so a lower rank's malformed or read-failure detail is deliberately suppressed
    // once a higher one has enforced capture on. What reaches this field is therefore the *deciding*
    // rank's malformed detail, or -- only when neither policy rank decides anything -- a bare
    // read-failure detail kept for diagnostics even though nothing is enforced.
    //
    // That is why SettingsWindow derives its notice structurally instead, from the resolved Source
    // and Enabled, in ResolveEnforcedNoticeText: an earlier version keyed off this field's
    // non-nullness and could render "a setting could not be read" on a machine that was in fact
    // actively enforced on. Note too that a failed read folds to Absent, which does not disable the
    // checkbox at all; only a Malformed value does. The field never carries the rejected value
    // (#62 constraint 2).
    private readonly CaptureAtLaunchPolicy _captureAtLaunchPolicy;
    private readonly string? _captureAtLaunchPolicyDetail;
    private readonly Action<AvailableRelease>? _applyUpdate;
    // #76 (M-A, refined across two further Copilot review rounds): true only between a manual
    // Start that just resumed a pause this process could not itself explain (its own effective
    // value was already false, so some *other* layer -- e.g. a switch on a different shortcut --
    // must have caused the pause) and the StopCapture call that finally decides that stop's
    // outcome, which reads and then clears it -- see both call sites' remarks. Without this flag,
    // such a Start (AfterSuccessfulManualStart is unconditional) followed by such a Stop
    // (AfterSuccessfulUserStop stays correctly gated on automaticStartConfigured, so it never
    // manufactures a pause from nothing) would silently erase a pause a switch elsewhere on the
    // same profile still needed -- a session-scoped echo of the same defect class this issue
    // exists to close.
    //
    // Three properties keep this from over-firing or under-firing: ToggleCapture *assigns* this
    // flag from a fresh condition on every Start (rather than only ever setting it true), so a
    // Start whose own effective value is already true -- where the ordinary gated pause/resume
    // already handles everything correctly -- explicitly clears any stale value left over from an
    // earlier, unrelated cycle; StopCapture consumes (reads, then resets to false) this flag only
    // once a stop attempt reaches a final outcome, so it can never survive to affect a second,
    // later Stop that has nothing to do with the Start that set it; and that reset is deliberately
    // withheld on a PreservedForRecovery (retryable) outcome, so a "Retry safe stop" click -- which
    // re-enters StopCapture on the *same* logical stop -- still sees the flag it needs. Deliberately
    // never persisted and never read outside this process.
    private bool _resumedAPauseThisSession;
    private readonly AppIdentityResolver _pickerIdentity = new();
    private readonly NotifyIcon _icon;
    private readonly DispatcherTimer _heartbeat;
    private readonly DispatcherTimer _pauseReminder;
    private EffectiveRecordingMode _recordingMode = EffectiveRecordingMode.SessionDefault;
    private readonly RecordingMode? _managedRecordingMode;
    private readonly UiLanguageDecision _language;
    private bool _continuousSession;
    private bool _pausedThisRun;

    private readonly ContextMenuStrip _menu = new();
    private readonly ToolStripMenuItem _statusItem = Label(IdleStatus);
    private readonly ToolStripMenuItem _consentStatusItem = Label(string.Empty);
    private readonly ToolStripMenuItem _recordingModeItem = Label(string.Empty);
    private readonly ToolStripMenuItem _labelStatusItem = Label(string.Empty);
    private readonly ToolStripMenuItem _deliveryItem = Label(string.Empty);
    private readonly ToolStripMenuItem _provisioningItem = Label(UiText.Format("Tray_ProvisioningFormat", UiText.Get("Delivery_NotProvisioned")));
    private readonly ToolStripMenuItem _streamingItem = Label(UiText.Format("Tray_StreamingFormat", UiText.Get("Delivery_UpToDate")));
    private readonly ToolStripMenuItem _screenshotDeliveryItem = Label(UiText.Format("Tray_ScreenshotsFormat", UiText.Get("Delivery_Waiting")));
    private readonly ToolStripMenuItem _narrationDeliveryItem = Label(UiText.Format("Tray_NarrationFormat", UiText.Get("Delivery_NotProvisioned")));
    private readonly ToolStripMenuItem _provisioningPasteItem;
    private readonly ToolStripMenuItem _workAccountSignInItem;
    private readonly ToolStripMenuItem _reArmItem = Label(string.Empty);
    private readonly ToolStripMenuItem _hotkeyItem = Label(string.Empty);
    private readonly ToolStripMenuItem _errorItem = Label(string.Empty);
    private readonly ToolStripMenuItem _captureItem;
    private readonly ToolStripMenuItem _markSessionEndItem;
    private readonly ToolStripMenuItem _declareLabelItem;
    private readonly ToolStripMenuItem _endLabelItem;
    private readonly ToolStripMenuItem _exemptItem;
    private readonly ToolStripMenuItem _settingsItem;
    private readonly ToolStripMenuItem _importArchiveItem;
    private readonly ToolStripMenuItem _statusWindowItem;
    private readonly ToolStripMenuItem _updateItem = Label(string.Empty);
    private readonly ToolStripMenuItem _answerConsentItem;
    private readonly ToolStripMenuItem _withdrawConsentItem;
    private readonly ToolStripMenuItem _giveConsentItem;

    // No valid policy means no recording, so this stays false until a verdict allows recording.
    private bool _consentAllowsRecording;
    private readonly WithdrawalGuard _withdrawal = new();
    private ConsentVerdict _consent = ConsentVerdict.NoRecording(ConsentStatus.NotSetUp);
    private RecordingMode? _deviceRecordingMode;
    private DeviceOperations _operations = DeviceOperations.Default;
    private int _pauseReminderMinutes = DefaultPauseReminderMinutes;

    /// <summary>Set by <see cref="ConsentCoordinator"/>. Each runs on the UI thread.</summary>
    internal Action? WithdrawConsentRequested { get; set; }
    internal Action? GiveConsentRequested { get; set; }
    internal Action? AnswerConsentRequested { get; set; }

    /// <summary>Set by <c>App</c>. Runs on the UI thread with every device policy that is applied.</summary>
    internal Action<DeviceOperations>? OperationsApplied { get; set; }

    /// <summary>
    /// Set by <c>App</c>. Read at capture start: whether the device has Entra ID enrollment, and the
    /// account name of the last Entra ID token (null before the first one).
    /// </summary>
    internal Func<(bool Configured, string? AccountName)>? ReadEntraAccount { get; set; }

    /// <summary>
    /// Set by <c>App</c>. Gives the stored random ID of this Windows profile, or creates and stores
    /// one. Called only when an anonymous capture starts.
    /// </summary>
    internal Func<string>? ReadOrCreateAnonymousId { get; set; }

    /// <summary>Overrides the production file picker in host tests.</summary>
    internal JazzArchiveTrayImport.IArchivePackagePicker? ArchivePackagePicker { get; set; }

    private CaptureEngine? _engine;
    private AppIdentityResolver? _identity;
    private UiaResolver? _uia;
    private UiaPasswordFieldLocator? _passwordFields;
    private InputHooks? _hooks;
    private ForegroundTracker? _foreground;
    private CaptureCoordinator? _coordinator;
    private HookWatchdog? _watchdog;
    private ReviewWindow? _review;
    private ClickHighlightOverlay? _highlight;
    private WasapiNarrationSource? _narration;
    private readonly GlobalHotkey _labelHotkey;

    private DateTimeOffset _startedAt;
    private string _traceId = string.Empty;
    // The provisioned bundle's company/Area/device, published by App on every credential read, and the
    // copy snapshotted at capture start so one session's records keep one identity even if the
    // bundle rotates mid-session.
    private EnrolledScope? _enrolledScope;
    private EnrolledScope? _sessionScope;
    // The user and machine names on this session's records, chosen at capture start like
    // _sessionScope, so one session never carries two values. A new policy with another
    // "identity in recordings" mode ends the capture.
    private RecordingLabels _sessionLabels = new(string.Empty, string.Empty);
    private RecordingIdentityMode _sessionIdentityMode = RecordingIdentityMode.Email;
    private string _spanId = string.Empty;
    private bool _capturing;
    private bool _didCapture;
    private bool _captureStopping;
    private bool _captureDrainFaulted;
    private bool _labelPromptOpen;

    /// <summary>Whether the end-state question is on screen; guards against a second one.</summary>
    private bool _endStatePromptOpen;
    private bool _settingsPromptOpen;
    private bool _disposed;
    private bool _completionDrainAttempted;
    private string? _settingsLoadDetail;
    private string? _lastError;
    private bool _recoveryPending;
    private bool _archiveImportRunning;
    private long _lastReArmCount;
    private AvailableRelease? _availableRelease;
    private bool _updateApplying;
    private bool _updateInstalling;
    private bool _voiceOnOpenLabel;
    private bool _micStartWarned;
    private PauseReminderWindow? _pauseReminderWindow;
    private DeviceCredentialStatus _provisioning = new(DeviceCredentialState.NotProvisioned, UiText.Get("Credential_NotProvisioned"));
    private EventDeliveryPresentation _streamDelivery = new(EventDeliveryPresentationState.NotProvisioned, 0);
    private ScreenshotDeliveryPresentation _screenshotDelivery =
        new(ScreenshotDeliveryPresentationState.NotProvisioned, 0);
    private NarrationDeliveryPresentation _narrationDelivery =
        new(NarrationDeliveryPresentationState.NotProvisioned, 0);
    private readonly Func<ActivityEvent, SessionContext, Task>? _sendEvent;
    private readonly Func<ArtifactDeliveryDescriptor, string?>? _screenshotDeliveryPreparer;
    private readonly Func<ArtifactDeliveryDescriptor, ActivityEvent, SessionContext, bool>? _narrationDeliveryHandler;

    private static readonly Icon IdleIcon = LoadIcon("tray-idle.ico");
    private static readonly Icon RecordingIcon = LoadIcon("tray-recording.ico");
    private static readonly Icon NarratingIcon = BuildNarratingIcon();

    /// <summary>
    /// Loads a tray glyph shipped beside the executable. The notification area is the only place
    /// the user can see this client at all, so a missing asset is a startup failure rather than
    /// something to paper over with a generic system icon nobody can pick out of a flyout.
    /// </summary>
    private static Icon LoadIcon(string fileName)
    {
        // Fully qualified: WPF's Shapes.Path is in scope here.
        string path = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", fileName);
        return new Icon(path);
    }

    /// <summary>Recording glyph with a large black microphone overlaid top-right, like a status badge.</summary>
    private static Icon BuildNarratingIcon()
    {
        const int size = 32;
        using Bitmap src = RecordingIcon.ToBitmap();
        using var bmp = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            g.DrawImage(src, 0, 0, size, size);
            using var black = new SolidBrush(Color.Black);
            using var pen = new Pen(Color.Black, 2.2f);
            pen.StartCap = System.Drawing.Drawing2D.LineCap.Round;
            pen.EndCap = System.Drawing.Drawing2D.LineCap.Round;
            float mx = 19f;
            float my = 1f;
            g.FillEllipse(black, mx + 4f, my, 8f, 12f);
            g.DrawArc(pen, mx + 1.5f, my + 4f, 13f, 13f, 15, 150);
            g.DrawLine(pen, mx + 8f, my + 16f, mx + 8f, my + 20f);
            g.DrawLine(pen, mx + 4f, my + 21f, mx + 12f, my + 21f);
        }

        IntPtr handle = bmp.GetHicon();
        try
        {
            using Icon tmp = Icon.FromHandle(handle);
            return (Icon)tmp.Clone();
        }
        finally
        {
            NativeMethods.DestroyIcon(handle);
        }
    }

    /// <summary>Creates the tray host and shows its icon in the notification area.</summary>
    /// <param name="settings">The host configuration for this run.</param>
    /// <param name="settingsLoadDetail">
    /// Why the saved preferences were unusable at startup, when they were, so the settings window
    /// can say so instead of silently presenting the defaults as if they were the user's choices.
    /// </param>
    public TrayHost(Settings settings, string? settingsLoadDetail = null, string? recoveryDetail = null, Func<ActivityEvent, SessionContext, Task>? sendEvent = null, Func<ArtifactDeliveryDescriptor, string?>? screenshotDeliveryPreparer = null, Func<ArtifactDeliveryDescriptor, ActivityEvent, SessionContext, bool>? narrationDeliveryHandler = null, bool captureAtLaunchFromLaunchSwitch = false, CaptureAtLaunchPolicy? captureAtLaunchPolicy = null, string? captureAtLaunchPolicyDetail = null, Action<AvailableRelease>? applyUpdate = null, EffectiveRecordingMode? initialRecordingMode = null, RecordingMode? managedRecordingMode = null, UiLanguageDecision? language = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _settingsLoadDetail = settingsLoadDetail;
        _lastError = recoveryDetail;
        _sendEvent = sendEvent;
        _screenshotDeliveryPreparer = screenshotDeliveryPreparer;
        _narrationDeliveryHandler = narrationDeliveryHandler;
        _captureAtLaunchFromLaunchSwitch = captureAtLaunchFromLaunchSwitch;
        _captureAtLaunchPolicy = captureAtLaunchPolicy ?? CaptureAtLaunchPolicy.None;
        _captureAtLaunchPolicyDetail = captureAtLaunchPolicyDetail;
        _applyUpdate = applyUpdate;
        _managedRecordingMode = managedRecordingMode;
        _language = language ?? UiLanguageDecision.Default;
        _recordingMode = initialRecordingMode ?? EffectiveRecordingMode.SessionDefault;
        _icon = new NotifyIcon
        {
            Icon = IdleIcon,
            Visible = true,
            Text = IdleTooltip,
        };
        _heartbeat = new DispatcherTimer { Interval = _settings.HeartbeatInterval };
        _heartbeat.Tick += (_, _) => OnHeartbeat();
        _pauseReminder = new DispatcherTimer { Interval = TimeSpan.FromMinutes(DefaultPauseReminderMinutes) };
        _pauseReminder.Tick += (_, _) => PostPauseReminder();

        _captureItem = MenuItem(UiText.Get("Tray_PauseCapture"), (_, _) => ToggleCapture());
        _markSessionEndItem = MenuItem(MarkSessionEndText, (_, _) => MarkSessionEnd(), enabled: false);
        _declareLabelItem = MenuItem(DeclareLabelText, (_, _) => DeclareLabel(), enabled: false);
        _endLabelItem = MenuItem(string.Empty, (_, _) => EndLabel(), enabled: false);
        _exemptItem = new ToolStripMenuItem(ExemptAppsText);
        // A closed item with no children has no chevron. Keep a dummy child so the cascade
        // marker is visible before hover; DropDownOpening replaces it with the live list.
        _exemptItem.DropDownItems.Add(new ToolStripMenuItem());
        _exemptItem.DropDownOpening += (_, _) => RebuildExemptMenu();
        _settingsItem = MenuItem(UiText.Get("Tray_Settings"), (_, _) => OpenSettings());
        _importArchiveItem = MenuItem(UiText.Get("Tray_ImportArchive"), (_, _) => BeginImportArchive());
        _statusWindowItem = MenuItem(UiText.Get("Tray_StatusWindow"), (_, _) => ((App)System.Windows.Application.Current).ShowStatus());
        _provisioningPasteItem = MenuItem(UiText.Get("Tray_ProvisionBundle"), (_, _) => ((App)System.Windows.Application.Current).ShowProvisioning());
        _workAccountSignInItem = MenuItem(UiText.Get("Tray_SignInWorkAccount"), (_, _) => ((App)System.Windows.Application.Current).SignInWithWorkAccount());
        _answerConsentItem = MenuItem(UiText.Get("Tray_AnswerConsent"), (_, _) => AnswerConsentRequested?.Invoke());
        _withdrawConsentItem = MenuItem(UiText.Get("Consent_WithdrawButton"), (_, _) =>
        {
            SuspendRecordingForWithdrawal();
            WithdrawConsentRequested?.Invoke();
        });
        _giveConsentItem = MenuItem(UiText.Get("Tray_GiveConsentAgain"), (_, _) => GiveConsentRequested?.Invoke());
        _answerConsentItem.Available = false;
        _withdrawConsentItem.Available = false;
        _giveConsentItem.Available = false;
        _updateItem.Click += (_, _) => RequestUpdate();

        // Registered for the life of the process rather than per capture: the user should learn
        // that the combination is unavailable when they open the menu, not the first time they
        // press it in the middle of the work they were trying to label.
        _labelHotkey = new GlobalHotkey(() => Marshal(ToggleLabelFromHotkey));
        _labelHotkey.Start();

        BuildMenu();
        RefreshStatus();
        if (_settings.CaptureAtLaunchPaused)
            StartPauseReminder();
        MicrophonePermission.RequestOnce();
    }

    /// <summary>Whether a capture is currently recording.</summary>
    public bool IsCapturing => _capturing;

    /// <summary>
    /// The preferences this host is actually running with. <c>App._settings</c> is the frozen
    /// startup snapshot; this field is replaced in place by <see cref="OpenSettings"/> and by the
    /// capture-at-launch pause/resume transitions, so anything that renders a preference to the
    /// user must read it from here. UI-thread only, like every other member of this type.
    /// </summary>
    internal Settings CurrentSettings => _settings;

    /// <summary>
    /// The effective capture-at-launch state this host is running with, recomputed on every read.
    /// The launch-switch and policy halves are fixed for the process; the user-setting half changes
    /// under OpenSettings and the pause/resume transitions, so this must never be cached. UI-thread
    /// only.
    /// </summary>
    internal EffectiveCaptureAtLaunch CurrentCaptureAtLaunch
    {
        get
        {
            EffectiveCaptureAtLaunch effective = EffectiveCaptureAtLaunch.Resolve(
                _settings.Persisted, _captureAtLaunchFromLaunchSwitch, _captureAtLaunchPolicy);
            if (_recordingMode.Mode == RecordingMode.Continuous && _pausedThisRun)
            {
                return effective with { Paused = true };
            }

            return effective;
        }
    }

    internal EffectiveRecordingMode CurrentRecordingMode => _recordingMode;

    /// <summary>The operational settings of the last device policy applied. UI-thread only.</summary>
    internal DeviceOperations CurrentOperations => _operations;

    /// <summary>Informational only: polling can never start, stop, or alter a capture.</summary>
    public void SetAvailableRelease(AvailableRelease? release)
    {
        _availableRelease = _operations.AutoUpdate ? release : null;
        RefreshStatus();
    }

    /// <summary>Whether the device policy allows the update loop to download and install.</summary>
    internal bool AutoUpdateAllowed => _operations.AutoUpdate;

    /// <summary>The denylist in force: the user's entries and the entries the administrator enforces.</summary>
    internal IReadOnlyList<string> EffectiveExcludedApplications =>
        ApplicationDenylist.Merge(_settings.ExcludedApplications, _operations.EnforcedExcludedApps);

    /// <summary>
    /// Takes the operational settings of the device policy. They replace the registry and the old
    /// <c>client-policy.json</c>.
    /// </summary>
    private void ApplyOperations(DeviceOperations operations)
    {
        _operations = operations;
        ApplyPauseReminderMinutes(operations.PauseReminderMinutes ?? DefaultPauseReminderMinutes);

        // A running capture takes the screenshot and paste-text switches at its next gesture.
        if (_coordinator is { } coordinator)
        {
            coordinator.ScreenshotsAllowed = operations.CaptureScreenshots;
            coordinator.ClipboardTextAllowed = operations.CaptureClipboard;
        }

        // Narration off ends an open label at once, so its clip stops now.
        if (VoiceConsent.PolicyEndsNarratedLabel(
                operations.CaptureNarration, _capturing, _engine?.IsNarrationRecording == true))
        {
            EndLabelForPolicy();
        }

        if (operations.VoiceConsentEpoch is int epoch)
        {
            HostSettings next = VoiceConsent.AfterPolicyEpoch(_settings.Persisted, epoch);
            if (next != _settings.Persisted)
            {
                PersistHostSettings(next);
            }
        }

        if (!operations.AutoUpdate && _availableRelease is not null && !_updateApplying)
        {
            _availableRelease = null;
        }

        OperationsApplied?.Invoke(operations);
    }

    private void ApplyPauseReminderMinutes(int minutes)
    {
        if (minutes == _pauseReminderMinutes) return;
        _pauseReminderMinutes = minutes;
        bool running = _pauseReminder.IsEnabled;
        _pauseReminder.Stop();
        if (minutes <= 0) return;
        _pauseReminder.Interval = TimeSpan.FromMinutes(minutes);
        if (running || (!_capturing && IsPauseReminderDue()))
            _pauseReminder.Start();
    }

    private void StartPauseReminder()
    {
        if (_pauseReminderMinutes > 0) _pauseReminder.Start();
    }

    /// <summary>The mode from the device policy wins over the registry.</summary>
    private void ApplyResolvedRecordingMode()
    {
        EffectiveRecordingMode nextMode = EffectiveRecordingMode.Resolve(
            _deviceRecordingMode, _managedRecordingMode);
        if (nextMode != _recordingMode)
        {
            ApplyRecordingModeChange(nextMode);
        }
    }

    /// <summary>
    /// Applies what the consent flow decided. Recording stops at once when it is not allowed, and a
    /// newly allowed continuous client starts. Nothing here records an answer.
    /// </summary>
    internal void ApplyConsentVerdict(ConsentVerdict verdict)
    {
        if (_disposed) return;
        // After a withdrawal click, a verdict that still allows recording is stale and cannot restart capture.
        verdict = _withdrawal.Apply(verdict);
        bool wasAllowed = _consentAllowsRecording;
        _consent = verdict;
        _consentAllowsRecording = verdict.MayRecord;
        _deviceRecordingMode = verdict.Mode;
        ApplyOperations(verdict.Settings);

        // A capture keeps the names it started with. When the company changes "identity in
        // recordings", the capture ends and a continuous client starts a new one with the new names.
        bool identityChanged = _capturing
            && verdict.MayRecord
            && verdict.Settings.RecordingIdentity != _sessionIdentityMode;

        // Same stop as a mode switch to session mode: the open segment ends cleanly and nothing records.
        if ((!verdict.MayRecord || identityChanged) && _capturing)
        {
            StopCapture();
            // The policy stopped this capture, not the person, so it is not a pause. A later
            // verdict that allows recording starts capture again.
            _pausedThisRun = false;
            _pauseReminder.Stop();
        }

        ApplyResolvedRecordingMode();

        if (verdict.MayRecord
            && (!wasAllowed || identityChanged)
            && !_capturing
            && _recordingMode.Mode == RecordingMode.Continuous
            && !CurrentCaptureAtLaunch.Paused)
        {
            _ = StartCapture();
        }

        RefreshStatus();
    }

    /// <summary>The person chose "Withdraw consent". Capture stops now, before the server is asked.</summary>
    internal void SuspendRecordingForWithdrawal()
    {
        _withdrawal.Request();
        _consentAllowsRecording = false;
        if (_capturing)
        {
            StopCapture();
        }

        RefreshStatus();
    }

    private bool IsPauseReminderDue() =>
        _operations.CaptureEnabled
        && (_settings.CaptureAtLaunchPaused
            || (_recordingMode.Mode == RecordingMode.Continuous && _pausedThisRun));

    private void ApplyRecordingModeChange(EffectiveRecordingMode next)
    {
        RecordingMode previous = _recordingMode.Mode;
        _recordingMode = next;

        if (previous == RecordingMode.Continuous && next.Mode == RecordingMode.Session)
        {
            _continuousSession = false;
            _pausedThisRun = false;
            if (_capturing)
            {
                StopCapture();
            }
        }
        else if (previous == RecordingMode.Session && next.Mode == RecordingMode.Continuous)
        {
            if (!_capturing && !CurrentCaptureAtLaunch.Paused)
            {
                _ = StartCapture();
            }
        }
    }

    /// <summary>
    /// Marks startup journal recovery as running. Until <see cref="CompleteRecovery"/> is called, no
    /// capture can start, because a new capture must not begin while an interrupted one is still
    /// being completed. UI-thread only.
    /// </summary>
    internal void BeginRecovery() => _recoveryPending = true;

    /// <summary>
    /// Ends the recovery window opened by <see cref="BeginRecovery"/> and shows its outcome.
    /// UI-thread only.
    /// </summary>
    /// <param name="recoveryDetail">What needs attention after recovery, or null when nothing does.</param>
    internal void CompleteRecovery(string? recoveryDetail)
    {
        _recoveryPending = false;
        if (recoveryDetail is not null)
        {
            _lastError = recoveryDetail;
        }
        else if (_lastError == RecoveryPendingMessage)
        {
            _lastError = null;
        }

        RefreshStatus();
    }

    /// <summary>Starts a capture: mints an engine, installs the hooks, and begins recording.</summary>
    public bool StartCapture()
    {
        if (_capturing)
        {
            return true;
        }

        if (!_consentAllowsRecording)
        {
            RefreshStatus();
            return false;
        }

        if (_recoveryPending)
        {
            _lastError = RecoveryPendingMessage;
            RefreshStatus();
            return false;
        }

        try
        {
            _lastReArmCount = 0;
            _captureStopping = false;
            _captureDrainFaulted = false;
            _completionDrainAttempted = false;
            _identity = new AppIdentityResolver();
            _uia = new UiaResolver(_identity, _settings.UiaTimeout, _settings.UiaLookupQuarantine);
            _uia.SourceFailed += OnUiaSourceFailed;
            _uia.Start();
            // Password lookup has its own STA worker and a longer budget than click resolution.
            // Sharing the click worker would let a subtree search delay the next click.
            var passwordFields = new UiaPasswordFieldLocator();
            passwordFields.Start();
            _passwordFields = passwordFields;

            // Built before the engine, and only when the user asked for it. A recorder that exists
            // opens no device on its own -- the microphone is opened by the first label and by
            // nothing else -- but a recorder that does not exist is the one guarantee that a
            // capture the user did not consent to narrate cannot record them by accident.
            _pauseReminder.Stop();
            // The device policy can turn narration off. Then no recorder exists for this capture.
            _narration = _operations.CaptureNarration
                ? new WasapiNarrationSource(
                    _settings.NarrationClipByteCeiling,
                    () => DateTimeOffset.UtcNow)
                : null;

            (bool entraConfigured, string? entraAccountName) = ReadEntraAccount?.Invoke() ?? (false, null);
            _sessionIdentityMode = _operations.RecordingIdentity;
            _sessionLabels = RecordingUser.Resolve(
                _settings.User,
                _settings.InstanceName,
                entraConfigured,
                entraAccountName,
                _sessionIdentityMode,
                ReadOrCreateAnonymousId ?? AnonymousRecordingId.Create);

            var config = new EngineConfig(
                _settings.CaptureRoot,
                _sessionLabels.User,
                _sessionLabels.Host,
                _settings.ProducerVersion,
                EffectiveExcludedApplications,
                ScreenshotsEnabled: _settings.ScreenshotsEnabled && _operations.CaptureScreenshots,
                () => DateTimeOffset.UtcNow)
            {
                // The device policy can force masking on. Nothing the user does turns it off.
                ForceMaskSecrets = _operations.ForceMaskSecrets,
                NarrationEnabled = _operations.CaptureNarration,
                NarrationSource = _narration,
                DeliveryObserver = SendCapturedEvent,
                ScreenshotDeliveryPreparer = _screenshotDeliveryPreparer,
                NarrationDeliveryHandler = TakeNarrationCustody,
            };

            _traceId = Guid.NewGuid().ToString("N");
            _spanId = Guid.NewGuid().ToString("N")[..16];
            _sessionScope = Volatile.Read(ref _enrolledScope);
            _engine = CaptureEngine.Start(config);
            _startedAt = DateTimeOffset.UtcNow;

            ApplyHighlightClicks(_settings.HighlightClicks);

            _coordinator = new CaptureCoordinator(
                _engine,
                _settings,
                _uia,
                _identity,
                () => DateTimeOffset.UtcNow,
                ReadGestureMetrics(),
                new ScreenCapture(_identity, () => DateTimeOffset.UtcNow, passwordFields),
                FlashHighlight);
            _coordinator.LabelChanged += OnLabelChanged;
            _coordinator.ScreenshotsAllowed = _operations.CaptureScreenshots;
            _coordinator.ClipboardTextAllowed = _operations.CaptureClipboard;
            _coordinator.Start();

            _hooks = new InputHooks(
                sample => _coordinator!.SubmitMouse(sample),
                sample => _coordinator!.SubmitKey(sample));
            _hooks.Start();

            _foreground = new ForegroundTracker(hwnd => _coordinator!.SubmitForeground(hwnd));
            _foreground.Start();

            _watchdog = new HookWatchdog(_hooks, _settings.HeartbeatInterval, OnHookReArmed);
            _watchdog.Start();

            _capturing = true;
            _didCapture = true;
            _continuousSession = _recordingMode.Mode == RecordingMode.Continuous;
            _pausedThisRun = false;
            _lastError = null;
            _heartbeat.Start();
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            TearDownCapture();
        }

        RefreshStatus();
        return _capturing;
    }

    /// <summary>Stops recording, commits, and opens the review window.</summary>
    public void StopCapture()
    {
        if (!_capturing || _engine is null) return;

        // #76 (M-A): read _resumedAPauseThisSession here; consumed (reset) below once this call
        // has actually finished the stop, not merely started it -- see the reset site's remarks
        // for why a PreservedForRecovery outcome must not clear it yet.
        bool resumedAPauseThisSession = _resumedAPauseThisSession;

        CaptureCompletionOutcome outcome = TryCompleteCapture();
        if (outcome != CaptureCompletionOutcome.PreservedForRecovery)
        {
            // A further Copilot review round found the previous version of this reset (running
            // unconditionally before TryCompleteCapture) silently lost the pause across a retry:
            // PreservedForRecovery means the drain timed out or faulted, capture keeps running,
            // and the tray offers "Retry safe stop" (CaptureStatusPresentation.Resolve's
            // SafeStopPending state) -- clicking it re-enters this same method. Resetting on that
            // outcome would make the marker already gone by the time the retried Stop actually
            // commits, exactly reintroducing the bug this field exists to fix. Only a final
            // outcome -- Committed, or the defensive NoActiveCapture case -- ends this marker's
            // one job of bridging to the *next* Stop call, which for a retryable failure is the
            // retry itself, not some later, unrelated Stop.
            _resumedAPauseThisSession = false;
        }

        bool committed = outcome == CaptureCompletionOutcome.Committed;
        if (committed && !_continuousSession)
        {
            // Stopping an automatically-started capture is an explicit pause, not a request to
            // erase the preference. A later manual Start resumes it; ordinary maintenance
            // shutdown stays on the shared completion path and does not alter this choice.
            // #76 (M-A): OR in resumedAPauseThisSession so a Stop that follows a Start which just
            // resumed a pause this process could not itself explain can re-record it, rather than
            // silently losing it -- see _resumedAPauseThisSession's own remarks.
            UpdateCaptureAtLaunchPreference(_settings.With(
                CaptureAtLaunchPreference.AfterUserStopCompletion(
                    _settings.Persisted, committed, CurrentCaptureAtLaunch.Enabled || resumedAPauseThisSession)));
        }

        RefreshStatus();
        if (committed)
        {
            _didCapture = true;
            if (_continuousSession)
            {
                _pausedThisRun = true;
            }

            _pauseReminder.Stop();
            if (IsPauseReminderDue())
            {
                StartPauseReminder();
            }
        }
    }

    /// <summary>
    /// Finishes this capture id and immediately starts a new stream. Not a Pause: OTLP/Files keep
    /// going under fresh session IDs, and no .jazz-archive is exported or queued.
    /// </summary>
    public void MarkSessionEnd()
    {
        if (!_capturing || !_continuousSession || _captureStopping || _labelPromptOpen || _endStatePromptOpen)
        {
            return;
        }

        CaptureCompletionOutcome outcome = TryCompleteCapture();
        RefreshStatus();
        if (ContinuousCapture.ShouldContinue(
                _continuousSession,
                outcome == CaptureCompletionOutcome.Committed,
                _pausedThisRun,
                _disposed))
        {
            _ = StartCapture();
        }
    }

    /// <summary>
    /// Asks the user what they are working on and opens a bracketed label around it. Declaring a
    /// second one while another is open closes the first, which is what the engine does anyway.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The prompt is modal, and a modal WPF dialog runs a nested dispatcher loop: the tray menu keeps
    /// pumping for as long as it is open, so <see cref="StopCapture"/> can run to completion
    /// underneath it and tear the pipeline down. Every piece of state read before the prompt is
    /// therefore stale by the time it returns, and has to be read again.
    /// </para>
    /// <para>
    /// A capture that ended while the prompt was open is not an error to report. The user chose to
    /// stop, the review window for the recording they just finished is already coming up, and a
    /// message box about a label they can no longer open would only stand between them and it.
    /// </para>
    /// </remarks>
    public void DeclareLabel()
    {
        // A second prompt stacked on the first is the same nested-pump hazard one step further on:
        // the menu item stays enabled while the dialog owns the screen. The end-state prompt can
        // outlive its label when the device policy ends it, so it blocks a new label too.
        if (!_capturing || _coordinator is null || _labelPromptOpen || _endStatePromptOpen
            || _engine?.OpenLabel is not null)
        {
            return;
        }

        string? text;
        bool recordNarration;
        _labelPromptOpen = true;
        try
        {
            text = LabelPromptWindow.Ask();
            if (text is null) return;
            recordNarration = ResolveVoiceForLabel();
        }
        finally
        {
            _labelPromptOpen = false;
        }

        // Re-read rather than reuse: the field checked above may since have been nulled by a stop,
        // and dereferencing it would take the process down with the archive awaiting review.
        CaptureCoordinator? coordinator = _coordinator;
        if (!_capturing || coordinator is null)
        {
            return;
        }

        _voiceOnOpenLabel = recordNarration;
        _micStartWarned = false;
        if (recordNarration)
            MicrophonePermission.RequestOnce();
        coordinator.SubmitLabelStart(text, recordNarration);
    }

    private bool ResolveVoiceForLabel()
    {
        // Narration turned off by the device policy: no recording and no voice-consent prompt.
        // A capture that started without narration gets it only at the next start.
        if (!_operations.CaptureNarration || _engine?.CapturePolicy.AllowsNarration != true) return false;
        if (VoiceConsent.RecordWithoutPrompt(_settings.Persisted)) return true;
        if (!VoiceConsent.ShouldPrompt(_settings.Persisted)) return false;
        VoiceConsentWindow answer = VoiceConsentWindow.Ask();
        HostSettings next = VoiceConsent.AfterPrompt(_settings.Persisted, answer.Record, answer.DontAskAgain);
        if (next != _settings.Persisted)
            PersistHostSettings(next);
        return answer.Record;
    }

    /// <summary>
    /// What <see cref="GlobalHotkey.DisplayName"/> does: closes the open label, or opens a new one.
    /// </summary>
    /// <remarks>
    /// The same toggle the macOS client binds ⌥⌘L to. Pressed with no capture running it says so on
    /// the menu instead of doing nothing at all — an unexplained no-op from a global shortcut is
    /// indistinguishable from a broken one.
    /// </remarks>
    public void ToggleLabelFromHotkey()
    {
        if (!_capturing || _engine is null)
        {
            _lastError = UiText.Format(HotkeyNeedsCaptureFormatKey, GlobalHotkey.DisplayName);
            RefreshStatus();
            return;
        }

        if (_engine.OpenLabel is not null)
        {
            EndLabel();
            return;
        }

        DeclareLabel();
    }

    /// <summary>
    /// Asks what the finished state looks like, then closes the open bracketed label with the
    /// answer. Does nothing when none is open.
    /// </summary>
    /// <remarks>
    /// The label stays open while the question is on screen, so a microphone that records this
    /// label also records a spoken answer. The dialog is modal and the tray menu keeps pumping under
    /// it (see <see cref="DeclareLabel"/>), so the capture state is read again after it returns.
    /// </remarks>
    public void EndLabel()
    {
        if (!_capturing || _coordinator is null || _endStatePromptOpen
            || _engine?.OpenLabel is not { } open)
        {
            return;
        }

        string? endState;
        _endStatePromptOpen = true;
        RefreshStatus();
        try
        {
            endState = LabelEndStateWindow.Ask(open.Text, _voiceOnOpenLabel);
        }
        finally
        {
            _endStatePromptOpen = false;
        }

        _voiceOnOpenLabel = false;
        _micStartWarned = false;
        CaptureCoordinator? coordinator = _coordinator;
        if (_capturing && coordinator is not null && _engine?.OpenLabel?.LabelId == open.LabelId)
        {
            coordinator.SubmitLabelEnd(endState);
        }
        RefreshStatus();
    }

    /// <summary>
    /// Closes the open label for the device policy: no end-state prompt and no end state, so the
    /// microphone stops at once.
    /// </summary>
    /// <remarks>
    /// This also works while the user's end-state prompt is open. The prompt then closes a label
    /// that is already ended, so <see cref="EndLabel"/> drops its answer.
    /// </remarks>
    private void EndLabelForPolicy()
    {
        if (_coordinator is not { } coordinator || _engine?.OpenLabel is null)
        {
            return;
        }

        _voiceOnOpenLabel = false;
        _micStartWarned = false;
        coordinator.SubmitLabelEnd();
        RefreshStatus();
    }

    /// <summary>
    /// Opens the settings pane and adopts whatever the user saved.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The new exclusion list reaches the pipeline the next time a capture starts, because that is
    /// when the policy is frozen and written into the archive. The window says so plainly while a
    /// capture is running, so nobody is left believing an edit took effect that did not.
    /// </para>
    /// <para>
    /// Modal, and guarded against a second instance, for the same reason the label prompt is: a
    /// modal WPF dialog runs a nested dispatcher loop, so the tray menu keeps pumping underneath it
    /// and can be clicked again.
    /// </para>
    /// </remarks>
    public void OpenSettings()
    {
        if (_settingsPromptOpen)
        {
            return;
        }

        _settingsPromptOpen = true;
        try
        {
            var window = new SettingsWindow(
                _settings,
                _capturing,
                CurrentCaptureAtLaunch,
                _settingsLoadDetail,
                _captureAtLaunchPolicyDetail,
                screenshotsLockedOff: !_operations.CaptureScreenshots,
                narrationLockedOff: !_operations.CaptureNarration,
                language: _language);
            window.ShowDialog();
            if (window.Saved is { } saved)
            {
                _settings = _settings.With(saved);

                // A successful save supersedes whatever could not be read at startup.
                _settingsLoadDetail = null;
                ApplyHighlightClicks(_settings.HighlightClicks);
            }
        }
        finally
        {
            _settingsPromptOpen = false;
        }

        RefreshStatus();
    }

    /// <summary>Opens (or focuses) the review window for the committed archive.</summary>
    public void OpenReview()
    {
        if (_engine is null || _engine.State == EngineState.Recording)
        {
            return;
        }

        if (_review is null || !_review.IsLoaded)
        {
            _review = new ReviewWindow(_engine, _settings);
            _review.Closed += (_, _) => _review = null;
        }

        _review.Show();
        _review.Activate();
    }

    /// <summary>Shuts the tray host down and releases every resource.</summary>
    public void Quit()
    {
        // Quit delegates its one completion attempt to Dispose. Adding a separate
        // TryCompleteCapture call here would retry a timed-out drain immediately, turning one
        // user Quit into two bounded waits.
        Dispose();
        System.Windows.Application.Current?.Shutdown();
    }

    /// <summary>
    /// Stops admission and commits an active capture for installer maintenance without opening
    /// review or creating confirmation, export, or delivery intent. A failed drain leaves the
    /// journal and process alive so replacement fails closed.
    /// </summary>
    public bool TryPrepareForMaintenance()
    {
        bool committed = TryCompleteCapture() != CaptureCompletionOutcome.PreservedForRecovery;
        RefreshStatus();
        return committed;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            TryCompleteCapture();
        }
        catch (Exception)
        {
            // Shutdown must not surface a .NET crash dialog. The journal already survives an
            // incomplete drain; a thrown completion is recovery, not a user-facing failure.
        }

        try
        {
            _heartbeat.Stop();
            _pauseReminder.Stop();
            TearDownCapture(drainCoordinator: !_completionDrainAttempted);
        }
        catch (Exception)
        {
            // Same rule: tearing down hooks/COM during process exit must not crash the tray.
        }

        try
        {
            // A capture left for recovery keeps up to one flush interval of events in memory.
            _engine?.FlushJournal();
        }
        catch (Exception)
        {
            // Same rule: the journal is already fenced or gone, and recovery handles what is on disk.
        }

        // Released explicitly: a hotkey left registered would keep the combination away from every
        // other application until the process actually exits.
        _labelHotkey.Dispose();
        _icon.Visible = false;
        _icon.ContextMenuStrip = null;
        _menu.Dispose();
        _icon.Dispose();
    }

    /// <summary>Single idempotent local completion path for user, WPF, and maintenance shutdown.</summary>
    private CaptureCompletionOutcome TryCompleteCapture()
    {
        if (!_capturing || _engine is null) return CaptureCompletionOutcome.NoActiveCapture;

        _captureStopping = true;
        DrainAttempt drainAttempt = DrainAttempt.Drained;
        try
        {
            CaptureCompletionOutcome outcome = OrderlyCaptureCompletion.TryCommit(
                _engine,
                () =>
                {
                    _heartbeat.Stop();
                    _watchdog?.Stop();
                    _foreground?.Stop();
                    _hooks?.Stop();
                },
                () =>
                {
                    if (_coordinator is not null)
                    {
                        _completionDrainAttempted = true;
                        drainAttempt = _coordinator.DrainAndStop();
                    }
                    return drainAttempt == DrainAttempt.Drained;
                });
            if (outcome == CaptureCompletionOutcome.PreservedForRecovery)
            {
                _captureDrainFaulted = drainAttempt == DrainAttempt.Faulted;
                _lastError = _captureDrainFaulted
                    ? UiText.Get("Tray_CapturePipelineFaulted")
                    : UiText.Get("Tray_CaptureDrainTimedOut");
                return outcome;
            }

            if (outcome == CaptureCompletionOutcome.NoActiveCapture)
            {
                TearDownCapture(drainCoordinator: true);
                _captureStopping = false;
                return outcome;
            }
        }
        catch (Exception)
        {
            _lastError = UiText.Get("Tray_CaptureCompletionFailed");
            // Completion may fail before the coordinator drain delegate runs (for example while
            // stopping admission). Release resources either way, but drain at most once.
            TearDownCapture(drainCoordinator: !_completionDrainAttempted);
            _captureStopping = false;
            _captureDrainFaulted = false;
            return CaptureCompletionOutcome.PreservedForRecovery;
        }

        TearDownCapture(drainCoordinator: false);
        _captureStopping = false;
        _captureDrainFaulted = false;
        return CaptureCompletionOutcome.Committed;
    }

    private void ToggleCapture()
    {
        if (_capturing)
        {
            if (_endStatePromptOpen)
            {
                return;
            }

            // A user stop with a label open asks the end-state question first; the queued
            // label_end is drained before the engine stops.
            if (_engine?.OpenLabel is not null)
            {
                EndLabel();
            }

            StopCapture();
        }
        else
        {
            if (StartCapture())
            {
                // #76 (M-A, refined per a Copilot review round): remember, for this process only,
                // that this Start is the one resuming a pause it cannot itself explain -- i.e. its
                // own effective value was already false, so some *other* layer (typically a
                // switch on a different shortcut) must be the reason a pause was on record at
                // all. A plain assignment, not a conditional set: this replaces any leftover value
                // from an earlier, unrelated Start/Stop pair in the same session rather than only
                // ever turning true and never resetting. When Enabled is already true here, the
                // ordinary gated pause/resume already handles everything correctly and this flag
                // must stay false, or a later Stop -- after the user has since turned their own
                // preference off through Settings -- could manufacture a pause nothing configured.
                // See _resumedAPauseThisSession's own remarks.
                _resumedAPauseThisSession = !CurrentCaptureAtLaunch.Enabled && _settings.CaptureAtLaunchPaused;

                UpdateCaptureAtLaunchPreference(_settings.With(
                    CaptureAtLaunchPreference.AfterSuccessfulManualStart(
                        _settings.Persisted, CurrentCaptureAtLaunch.Enabled)));
            }
        }
    }

    private void UpdateCaptureAtLaunchPreference(Settings updated)
    {
        if (updated == _settings)
        {
            return;
        }

        _settings = updated;
        try
        {
            HostSettingsStore.Save(_settings.SettingsFilePath, _settings.Persisted);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            _lastError = UiText.Format("Tray_LaunchPreferenceNotSavedFormat", ex.Message);
        }
    }

    private void TearDownCapture(bool drainCoordinator = true)
    {
        // The re-arm count is a per-session diagnostic the menu keeps showing after the hooks are gone.
        _lastReArmCount = _hooks?.ReArmCount ?? _lastReArmCount;

        _watchdog?.Dispose();
        _watchdog = null;
        _foreground?.Dispose();
        _foreground = null;
        _hooks?.Dispose();
        _hooks = null;
        if (_coordinator is not null)
        {
            _coordinator.LabelChanged -= OnLabelChanged;
            if (drainCoordinator)
            {
                _coordinator.DrainAndStop();
            }
            _coordinator.Dispose();
            _coordinator = null;
        }

        if (_uia is not null)
        {
            _uia.SourceFailed -= OnUiaSourceFailed;
            _uia.Dispose();
            _uia = null;
        }

        if (_passwordFields is not null)
        {
            _passwordFields.Dispose();
            _passwordFields = null;
        }

        // The microphone outlives the capture by nothing at all. In the ordinary path the engine's
        // own Stop has already closed the open label and sealed its clip, so this releases a
        // recorder that holds no device; on the path where Stop threw, this is what still ends the
        // recording. Either way no code below this line can open a microphone.
        if (_narration is not null)
        {
            _narration.Dispose();
            _narration = null;
        }

        // The overlay outlives nothing: it is a visible mark on the user's screen that says a
        // capture is watching, so it goes away at the same moment the capture does.
        if (_highlight is not null)
        {
            ClickHighlightOverlay overlay = _highlight;
            _highlight = null;
            Marshal(overlay.Dispose);
        }

        _voiceOnOpenLabel = false;
        _micStartWarned = false;
        _capturing = false;
    }

    /// <summary>Turns the click overlay on or off immediately, including during an active capture.</summary>
    private void ApplyHighlightClicks(bool enabled)
    {
        if (enabled)
        {
            _highlight ??= new ClickHighlightOverlay();
            return;
        }

        if (_highlight is null)
        {
            return;
        }

        ClickHighlightOverlay overlay = _highlight;
        _highlight = null;
        overlay.Dispose();
    }

    /// <summary>
    /// Draws one click highlight. Called from the coordinator's worker thread, so the work is
    /// handed to the dispatcher that owns the overlay window rather than done in place.
    /// </summary>
    private void FlashHighlight(BoundingBox bounds)
    {
        if (!_settings.HighlightClicks)
        {
            return;
        }

        Marshal(() =>
        {
            _highlight ??= new ClickHighlightOverlay();
            _highlight.Flash(bounds);
        });
    }

    /// <summary>Runs an action on the UI thread, in place when already there.</summary>
    private void Marshal(Action action)
    {
        if (_heartbeat.Dispatcher.CheckAccess())
        {
            action();
            return;
        }

        _heartbeat.Dispatcher.BeginInvoke(action);
    }

    private void OnHeartbeat()
    {
        PollCapabilities();
        RefreshStatus();
    }

    private void PollCapabilities()
    {
        if (_coordinator is null)
        {
            return;
        }

        bool hooksLive = _hooks?.IsInstalled ?? false;
        _coordinator.EmitCapability(Sample(Capability.PointerCapture, hooksLive));
        _coordinator.EmitCapability(Sample(Capability.KeyboardCapture, hooksLive));
        _coordinator.EmitCapability(Sample(Capability.AccessibilityContext, _uia?.IsReady ?? false));
    }

    private static CapabilitySample Sample(Capability capability, bool available) => available
        ? new CapabilitySample(
            capability,
            CapabilityAuthorization.Granted,
            CapabilityAvailability.Available,
            CapabilityReason.PermissionGranted)
        : new CapabilitySample(
            capability,
            CapabilityAuthorization.Granted,
            CapabilityAvailability.Unavailable,
            CapabilityReason.SourceFailure,
            "modality not supplying evidence");

    private void OnHookReArmed()
    {
        if (_coordinator is null || _hooks is null)
        {
            return;
        }

        string detail = "event tap re-armed " + _hooks.ReArmCount.ToString(CultureInfo.InvariantCulture);
        foreach (Capability capability in new[] { Capability.PointerCapture, Capability.KeyboardCapture })
        {
            _coordinator.EmitCapability(new CapabilitySample(
                capability,
                CapabilityAuthorization.Granted,
                CapabilityAvailability.Unavailable,
                CapabilityReason.EventTapTimeout,
                detail));
            _coordinator.EmitCapability(new CapabilitySample(
                capability,
                CapabilityAuthorization.Granted,
                CapabilityAvailability.Available,
                CapabilityReason.SourceRecovered,
                detail));
        }

        _lastError = UiText.Format(ReArmFormatKey, _hooks.ReArmCount);
        RefreshStatus();
    }

    /// <summary>
    /// A label boundary reached the engine. The coordinator raises this on its worker thread, and
    /// the menu belongs to the UI thread, so the refresh is marshalled rather than done in place.
    /// </summary>
    private void OnLabelChanged() => Marshal(() =>
    {
        RefreshStatus();
        WarnIfMicrophoneDidNotStart();
    });

    private void WarnIfMicrophoneDidNotStart()
    {
        if (_micStartWarned || !_voiceOnOpenLabel || _engine is null || _engine.IsNarrationRecording)
            return;

        _micStartWarned = true;
        _lastError = UiText.Get("Tray_MicrophoneDidNotStart");
        RefreshStatus();
        _icon.ShowBalloonTip(
            15000,
            "Jazz Capture",
            UiText.Get("Tray_MicrophoneDidNotStart"),
            ToolTipIcon.Warning);
    }

    private void OnUiaSourceFailed(string message)
    {
        _coordinator?.EmitCapability(new CapabilitySample(
            Capability.AccessibilityContext,
            CapabilityAuthorization.Granted,
            CapabilityAvailability.Unavailable,
            CapabilityReason.SourceFailure,
            message.Length > CapabilityObservation.MaxDetailLength
                ? message[..CapabilityObservation.MaxDetailLength]
                : message));
    }

    private static GestureMetrics ReadGestureMetrics() => new(
        NativeMethods.GetDoubleClickTime(),
        NativeMethods.GetSystemMetrics(NativeMethods.SM_CXDOUBLECLK),
        NativeMethods.GetSystemMetrics(NativeMethods.SM_CYDOUBLECLK),
        NativeMethods.GetSystemMetrics(NativeMethods.SM_CXDRAG),
        NativeMethods.GetSystemMetrics(NativeMethods.SM_CYDRAG));

    /// <summary>
    /// Assembles the tray menu once. Every later change is a property update on these items: the
    /// heartbeat fires while recording, and disposing the strip there would pull the menu out from
    /// under a user who has it open.
    /// </summary>
    private void BuildMenu()
    {
        _menu.Items.Add(_statusItem);
        _menu.Items.Add(_consentStatusItem);
        _menu.Items.Add(_recordingModeItem);
        _menu.Items.Add(_labelStatusItem);
        _menu.Items.Add(_deliveryItem);
        _menu.Items.Add(_provisioningItem);
        _menu.Items.Add(_streamingItem);
        _menu.Items.Add(_screenshotDeliveryItem);
        _menu.Items.Add(_narrationDeliveryItem);
        _menu.Items.Add(_provisioningPasteItem);
        _menu.Items.Add(_workAccountSignInItem);
        _menu.Items.Add(_reArmItem);
        _menu.Items.Add(_hotkeyItem);
        _menu.Items.Add(_errorItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(_answerConsentItem);
        _menu.Items.Add(_withdrawConsentItem);
        _menu.Items.Add(_giveConsentItem);
        _menu.Items.Add(_captureItem);
        _menu.Items.Add(_markSessionEndItem);
        _menu.Items.Add(_declareLabelItem);
        _menu.Items.Add(_endLabelItem);
        _menu.Items.Add(_exemptItem);
        _menu.Items.Add(_settingsItem);
        _menu.Items.Add(_importArchiveItem);
        _menu.Items.Add(_statusWindowItem);
        _menu.Items.Add(_updateItem);

        _icon.ContextMenuStrip = _menu;
    }

    /// <summary>Accepts safe state text only; credentials and endpoints never reach the tray.</summary>
    public void SetProvisioningStatus(DeviceCredentialStatus status)
    {
        _provisioning = status;
        Marshal(RefreshStatus);
    }

    /// <summary>
    /// Publishes the provisioned bundle's company, Area and device ids (all null when no bundle is
    /// provisioned). Read once at capture start; a session already running keeps its snapshot.
    /// </summary>
    /// <remarks>
    /// The enrolled Area is stamped as <c>area.id</c> so the recording files under that Area rather
    /// than General. The bundle carries no Area name and the Windows client does not read the
    /// device recording plan yet (the Windows picker is Wave 3), so <c>area.name</c> stays empty.
    /// </remarks>
    public void SetEnrolledScope(string? companyId, string? areaId, string? deviceId) =>
        Volatile.Write(ref _enrolledScope,
            string.IsNullOrEmpty(companyId) && string.IsNullOrEmpty(areaId) && string.IsNullOrEmpty(deviceId)
                ? null
                : new EnrolledScope(NullIfEmpty(companyId), NullIfEmpty(areaId), NullIfEmpty(deviceId)));

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    private sealed record EnrolledScope(string? CompanyId, string? AreaId, string? DeviceId);

    private void SendCapturedEvent(CaptureEngine engine, ActivityEvent activityEvent)
    {
        if (_sendEvent is null) return;
        _ = _sendEvent(ForDelivery(activityEvent), BuildSessionContext(engine));
    }

    /// <summary>
    /// Matches <see cref="EngineConfig.NarrationDeliveryHandler"/>'s shape. Builds the
    /// <see cref="SessionContext"/> exactly as <see cref="SendCapturedEvent"/> does -- via the shared
    /// <see cref="BuildSessionContext"/> helper, so the two can never drift -- and forwards to the
    /// App-supplied delegate, which reads its own narration stager. Returns <see langword="false"/>
    /// when no delegate was supplied (narration delivery not wired up at all).
    /// </summary>
    private bool TakeNarrationCustody(CaptureEngine engine, ArtifactDeliveryDescriptor descriptor, ActivityEvent activityEvent)
    {
        if (_narrationDeliveryHandler is null)
        {
            return false;
        }

        return _narrationDeliveryHandler(descriptor, ForDelivery(activityEvent), BuildSessionContext(engine));
    }

    /// <summary>
    /// The one <see cref="SessionContext"/> expression both <see cref="SendCapturedEvent"/> and
    /// <see cref="TakeNarrationCustody"/> need, factored out so the two can never drift (issue #84,
    /// §3.9).
    /// </summary>
    private SessionContext BuildSessionContext(CaptureEngine engine) =>
        new(engine.Identity.SessionId, _traceId, _spanId,
            engine.StartedAt, null, _sessionLabels.User, _sessionLabels.Host,
            AreaId: _sessionScope?.AreaId, AreaName: null,
            CompanyId: _sessionScope?.CompanyId,
            // The device ID is a hash of the person and the machine, so anonymous records leave it out.
            DeviceId: _sessionLabels.Anonymous ? null : _sessionScope?.DeviceId);

    /// <summary>In anonymous mode, the event without the user profile folder in its application path.</summary>
    private ActivityEvent ForDelivery(ActivityEvent activityEvent) =>
        _sessionLabels.Anonymous
            ? RecordingUser.HideProfileFolder(activityEvent, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))
            : activityEvent;

    /// <summary>Accepts safe state text only; credentials, endpoints and file paths never reach the
    /// tray. A distinct line from <see cref="SetScreenshotDeliveryStatus"/>: capture, screenshot
    /// delivery and event delivery are three separate, independently visible tray states.</summary>
    public void SetStreamingStatus(EventDeliveryPresentation status)
    {
        _streamDelivery = status;
        Marshal(RefreshStatus);
    }

    /// <summary>Accepts safe state text only; credentials, endpoints and file paths never reach the
    /// tray. A distinct line from <see cref="SetStreamingStatus"/>: capture and screenshot delivery
    /// are separate, independently visible tray states.</summary>
    public void SetScreenshotDeliveryStatus(ScreenshotDeliveryPresentation status)
    {
        _screenshotDelivery = status;
        Marshal(RefreshStatus);
    }

    /// <summary>Accepts safe state text only; credentials, endpoints and file paths never reach the
    /// tray. A distinct line from every other delivery state: capture, screenshot delivery, event
    /// delivery and narration delivery are four separate, independently visible tray states
    /// (issue #84).</summary>
    public void SetNarrationDeliveryStatus(NarrationDeliveryPresentation status)
    {
        _narrationDelivery = status;
        Marshal(RefreshStatus);
    }

    /// <summary>Updates the tooltip and every menu line in place, open menu or not.</summary>
    private void RefreshStatus()
    {
        CaptureStatusPresentation presentation = CaptureStatusPresentation.Resolve(
            _capturing && _engine is not null,
            _captureStopping,
            _captureDrainFaulted);
        bool recording = presentation.ShowsRecording;
        string status = recording
            ? UiText.Format(
                RecordingFormatKey,
                DateTimeOffset.UtcNow - _startedAt,
                _engine!.EventCount)
            : presentation.State == CapturePresentationState.Idle
                ? (!_consentAllowsRecording
                    ? _consent.StatusText
                    : _pausedThisRun || _settings.CaptureAtLaunchPaused ? UiText.Get("Tray_PausedByYou") : IdleStatus)
                : presentation.Status;

        _recordingModeItem.Available = true;
        _recordingModeItem.Text = Truncate(_recordingMode.TrayDescription);

        LabelSegment? open = recording ? _engine!.OpenLabel : null;
        bool narrating = _voiceOnOpenLabel && recording;
        _icon.Icon = narrating ? NarratingIcon : recording ? RecordingIcon : IdleIcon;
        _icon.Text = presentation.State == CapturePresentationState.Idle && !IsPauseReminderDue() && _consentAllowsRecording
            ? IdleTooltip
            : Truncate("Jazz Capture - " + (narrating ? UiText.Format("Tray_NarratingFormat", status) : status));
        _statusItem.Text = status;
        _consentStatusItem.Available = true;
        _consentStatusItem.Text = Truncate(
            _consent.Status == ConsentStatus.CaptureOffByAdmin ? _consent.StatusText : UiText.Format("Tray_ConsentFormat", _consent.StatusText));
        _answerConsentItem.Available = _consent.Prompt != ConsentPrompt.None;
        _withdrawConsentItem.Available = _consent.CanWithdraw;
        _giveConsentItem.Available = _consent.CanGiveConsent;
        _labelStatusItem.Available = open is not null;
        _declareLabelItem.Enabled = recording && open is null && !_endStatePromptOpen;
        _endLabelItem.Available = open is not null;
        if (open is not null)
        {
            // The engine is asked, not the settings and not the recorder: it is the only party that
            // knows a clip actually started, and a microphone indicator that reports the intention
            // rather than the fact is worse than none — it would stay lit through a refusal.
            _labelStatusItem.Text = Truncate(
                UiText.Format(
                    _engine!.IsNarrationRecording ? NarratedLabelFormatKey : OpenLabelFormatKey,
                    open.Text));
            _endLabelItem.Text = Truncate(UiText.Format(EndLabelFormatKey, open.Text));
            _endLabelItem.Enabled = true;
        }

        // What is still waiting to leave the machine, and what stopped it last. The line hides
        // itself when there is nothing to say, like every other diagnostic here, but it never hides
        // a delivery that failed permanently: that archive will not leave on its own, and the
        // notification area is the only place this client can say so.
        _deliveryItem.Available = false;

        _provisioningItem.Available = true;
        _provisioningItem.Text = Truncate(UiText.Format("Tray_ProvisioningFormat", _provisioning.Reason));
        _streamingItem.Available = true;
        _streamingItem.Text = Truncate(UiText.Format("Tray_StreamingFormat", _streamDelivery.Describe()));
        _screenshotDeliveryItem.Available = true;
        _screenshotDeliveryItem.Text = Truncate(UiText.Format("Tray_ScreenshotsFormat", _screenshotDelivery.Describe()));

        // Unlike Streaming: and Screenshots:, this line hides itself when it has nothing to say
        // (issue #84, §2.8): narration is off by default (#53 scope 4's reasoning extends to it),
        // and a permanent "Narration: up to date" on a profile that never records audio is noise.
        // The Count > 0 clause keeps clips staged before the user turned narration off still
        // visible, and Unavailable is shown regardless of the setting -- a broken spool is worth
        // reporting even on a profile that currently has narration off.
        _narrationDeliveryItem.Available =
            _settings.NarrationEnabled
            || _narrationDelivery.Count > 0
            || _narrationDelivery.State == NarrationDeliveryPresentationState.Unavailable;
        if (_narrationDeliveryItem.Available)
        {
            _narrationDeliveryItem.Text = Truncate(UiText.Format("Tray_NarrationFormat", _narrationDelivery.Describe()));
        }

        long reArms = _hooks?.ReArmCount ?? _lastReArmCount;
        _reArmItem.Available = reArms > 0;
        if (reArms > 0)
        {
            _reArmItem.Text = "! " + UiText.Format(ReArmFormatKey, reArms);
        }

        // A shortcut that does nothing has to say why. Without this line the user presses
        // Alt+Ctrl+L, nothing happens, and there is nowhere in the client that explains it.
        _hotkeyItem.Available = _labelHotkey.Failure is not null;
        if (_labelHotkey.Failure is { } hotkeyFailure)
        {
            _hotkeyItem.Text = "! " + Truncate(hotkeyFailure);
        }

        _errorItem.Available = _lastError is not null;
        if (_lastError is not null)
        {
            _errorItem.Text = "! " + Truncate(_lastError);
        }

        bool continuousUi = _continuousSession || _recordingMode.Mode == RecordingMode.Continuous;
        _captureItem.Text = continuousUi
            && presentation.State is CapturePresentationState.Idle or CapturePresentationState.Recording
                ? recording ? UiText.Get("Tray_PauseCapture") : UiText.Get("Tray_ResumeCapture")
                : presentation.ActionText;
        _markSessionEndItem.Available = _continuousSession;
        _markSessionEndItem.Enabled = recording && !_labelPromptOpen && !_endStatePromptOpen;
        _updateItem.Available = _availableRelease is not null;
        if (_availableRelease is not null)
        {
            if (_updateInstalling)
            {
                _updateItem.Text = UiText.Get("Tray_InstallingUpdate");
                _updateItem.Enabled = false;
            }
            else if (_updateApplying)
            {
                _updateItem.Text = UiText.Get("Tray_DownloadingUpdate");
                _updateItem.Enabled = false;
            }
            else
            {
                _updateItem.Text = UiText.Format("Tray_UpdateNowFormat", _availableRelease.Version);
                _updateItem.Enabled = true;
            }
        }
        _captureItem.Enabled = presentation.ActionEnabled && (_consentAllowsRecording || _capturing);
        _importArchiveItem.Enabled = !_archiveImportRunning && !_recoveryPending;
    }

    private void BeginImportArchive()
    {
        if (_archiveImportRunning)
        {
            return;
        }

        if (_recoveryPending)
        {
            _lastError = RecoveryPendingMessage;
            RefreshStatus();
            return;
        }

        _archiveImportRunning = true;
        RefreshStatus();
        try
        {
            string archivesRoot = Path.Combine(_settings.CaptureRoot, CaptureEngine.ArchivesDirectoryName);
            JazzArchiveTrayImport.IArchivePackagePicker picker =
                ArchivePackagePicker ?? new Win32JazzArchivePackagePicker();
            JazzArchiveTrayImport.Outcome outcome = JazzArchiveTrayImport.Run(
                archivesRoot,
                picker,
                BuildArchiveImportContext);
            if (outcome.Cancelled)
            {
                return;
            }

            if (outcome.Succeeded)
            {
                _lastError = null;
            }
            else
            {
                _lastError = outcome.Message;
            }

            _icon.ShowBalloonTip(
                15000,
                PauseReminderTitle,
                outcome.Message,
                outcome.Succeeded ? ToolTipIcon.Info : ToolTipIcon.Warning);
        }
        finally
        {
            _archiveImportRunning = false;
            RefreshStatus();
        }
    }

    private JazzArchiveImportContext BuildArchiveImportContext()
    {
        CaptureImportIdentityStore identities = new(_settings.CaptureRoot);
        CaptureImportIdentityStore.CaptureInstallationIdentity installation = identities.LoadOrCreate();
        CaptureImportIdentityStore.CaptureSourceIdentity source = identities.NativeSource();
        (bool entraConfigured, string? entraAccountName) = ReadEntraAccount?.Invoke() ?? (false, null);
        RecordingLabels labels = RecordingUser.Resolve(
            _settings.User,
            _settings.InstanceName,
            entraConfigured,
            entraAccountName,
            _operations.RecordingIdentity,
            ReadOrCreateAnonymousId ?? AnonymousRecordingId.Create);
        string importingUser = labels.User;
        string userNamespace = importingUser.Contains('@', StringComparison.Ordinal)
            ? "user.email"
            : "windows.username";
        return new JazzArchiveImportContext
        {
            ImportedBy = new JazzArchiveExternalIdentity(userNamespace, importingUser),
            ImportingOriginId = installation.OriginId,
            ImportingSourceId = source.SourceId,
            ImportingDevice = new JazzArchiveExternalIdentity("windows.device-name", _settings.InstanceName),
        };
    }

    private void RebuildExemptMenu()
    {
        _exemptItem.DropDownItems.Clear();

        IReadOnlyList<string> enforced = _operations.EnforcedExcludedApps;
        foreach (string id in EffectiveExcludedApplications)
        {
            string identity = id;
            if (ApplicationDenylist.IsEnforced(identity, enforced))
            {
                // Locked: set by the administrator, so there is no click handler.
                _exemptItem.DropDownItems.Add(new ToolStripMenuItem(UiText.Format(EnforcedEntryFormatKey, identity))
                {
                    Enabled = false,
                    ToolTipText = UiText.Get("Tray_EnforcedEntryTooltip"),
                });
                continue;
            }

            var item = new ToolStripMenuItem(identity);
            item.ToolTipText = UiText.Get("Tray_RemoveExemptTooltip");
            item.Click += (_, _) => RemoveExempt(identity);
            _exemptItem.DropDownItems.Add(item);
        }

        _exemptItem.DropDownItems.Add(new ToolStripSeparator());

        var running = new ToolStripMenuItem(AddRunningAppText);
        var denylist = new ApplicationDenylist(EffectiveExcludedApplications);
        foreach (RunningApplication application in RunningApplications.Enumerate(_pickerIdentity))
        {
            if (denylist.IsExcluded(application.Identity))
            {
                continue;
            }

            string identity = application.Identity.Value;
            var item = new ToolStripMenuItem(application.DisplayName + " (" + identity + ")");
            item.Click += (_, _) => AddExempt(identity);
            running.DropDownItems.Add(item);
        }

        if (running.DropDownItems.Count == 0)
        {
            running.Enabled = false;
        }

        _exemptItem.DropDownItems.Add(running);
    }

    private void AddExempt(string identity)
    {
        if (new ApplicationDenylist(EffectiveExcludedApplications).IsExcluded(identity))
        {
            return;
        }

        _settings = _settings with
        {
            ExcludedApplications = ApplicationDenylist.DistinctCovering(
                _settings.ExcludedApplications.Append(identity)),
        };
        PersistExemptSettings();
    }

    private void RemoveExempt(string identity)
    {
        if (ApplicationDenylist.IsEnforced(identity, _operations.EnforcedExcludedApps)) return;
        _settings = _settings with
        {
            ExcludedApplications = ApplicationDenylist.DistinctCovering(
                _settings.ExcludedApplications.Where(
                    entry => !string.Equals(entry, identity, StringComparison.OrdinalIgnoreCase))),
        };
        PersistExemptSettings();
    }

    private void PersistHostSettings(HostSettings next)
    {
        try
        {
            HostSettingsStore.Save(_settings.SettingsFilePath, next);
            _settings = _settings.With(next);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _lastError = UiText.Format("Tray_SettingsNotSavedFormat", ex.Message);
            RefreshStatus();
        }
    }

    private void PersistExemptSettings()
    {
        try
        {
            HostSettingsStore.Save(_settings.SettingsFilePath, _settings.Persisted);
            _lastError = _capturing ? UiText.Get("Tray_ExemptChangeNextCapture") : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _lastError = UiText.Format("Tray_SettingsNotSavedFormat", ex.Message);
        }

        RefreshStatus();
    }

    private void PostPauseReminder()
    {
        if (_capturing || !IsPauseReminderDue())
        {
            _pauseReminder.Stop();
            return;
        }

        _icon.BalloonTipTitle = PauseReminderTitle;
        _icon.BalloonTipText = PauseReminderBody;
        _icon.BalloonTipIcon = ToolTipIcon.Info;
        _icon.ShowBalloonTip(15000, PauseReminderTitle, PauseReminderBody, ToolTipIcon.Info);
        ShowPauseReminderWindow();
    }

    private void ShowPauseReminderWindow()
    {
        if (_pauseReminderWindow is not null)
        {
            _pauseReminderWindow.Activate();
            return;
        }

        var window = new PauseReminderWindow();
        _pauseReminderWindow = window;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_pauseReminderWindow, window))
                _pauseReminderWindow = null;
        };
        window.Show();
    }

    private static ToolStripMenuItem MenuItem(string text, EventHandler handler, bool enabled = true)
    {
        var item = new ToolStripMenuItem(text) { Enabled = enabled };
        item.Click += handler;
        return item;
    }

    /// <summary>A non-interactive line: status, a warning, or a placeholder.</summary>
    private static ToolStripMenuItem Label(string text) => new(text) { Enabled = false };

    private static string Truncate(string text) => text.Length <= 63 ? text : text[..60] + "...";

    internal void ShowUpdateBalloon(AvailableRelease release)
    {
        _icon.ShowBalloonTip(
            15000,
            "Jazz Capture",
            UiText.Format("Tray_UpdatingBalloonFormat", release.Version),
            ToolTipIcon.None);
    }

    internal void ReportUpdateFailed(string message)
    {
        _updateApplying = false;
        _updateInstalling = false;
        _lastError = message;
        RefreshStatus();
    }

    internal void ReportUpdateStarted()
    {
        _updateInstalling = true;
        RefreshStatus();
    }

    internal void BeginAutomaticUpdate()
    {
        if (_availableRelease is null || _updateApplying) return;
        _updateApplying = true;
        _lastError = null;
        RefreshStatus();
    }

    private void RequestUpdate()
    {
        if (!_operations.AutoUpdate || _availableRelease is null || _updateApplying || _applyUpdate is null) return;
        BeginAutomaticUpdate();
        _applyUpdate(_availableRelease);
    }
}
