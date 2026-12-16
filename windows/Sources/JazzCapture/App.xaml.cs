using System.Windows;
using System.Globalization;
using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Net.Http;
using System.Text;
using JazzCaptureCore;
using JazzCaptureCore.Archive;
using JazzCaptureCore.Journal;
using JazzCaptureCore.Enrollment;
using JazzCaptureCore.Delivery;
using JazzCaptureCore.Consent;
using JazzCaptureCore.Localization;

namespace JazzCapture;

/// <summary>
/// The application entry point. It has no main window: the whole UI is the tray icon, so the
/// application starts the <see cref="TrayHost"/> and only exits when the host asks it to.
/// </summary>
public partial class App
{
    private TrayHost? _host;
    private MaintenanceShutdownWindow? _maintenanceWindow;
    private Mutex? _instanceMutex;
    private bool _ownsInstanceMutex;
    private UserActivation? _activation;
    private FirstRunStateStore? _startupState;
    private Settings? _settings;
    // The UI language of this process. Resolved once, right after the settings are read; a change
    // in Settings or in the Language policy value takes effect at the next launch.
    private UiLanguageDecision _language = UiLanguageDecision.Default;
    // #60: read exactly once, alongside the launch switch, and never re-read for this process's
    // lifetime -- see OnStartup's own remarks on why a policy change takes effect only at the next
    // launch. _captureAtLaunchPolicyDetail is non-null only when a rank was Malformed or a registry
    // read failed; it never carries the rejected value itself (#62 constraint 2).
    private CaptureAtLaunchPolicy _captureAtLaunchPolicy = CaptureAtLaunchPolicy.None;
    private string? _captureAtLaunchPolicyDetail;
    private readonly CommandCenterUrlPolicyStore _commandCenterUrlPolicyStore = new();
    private OnboardingWindow? _statusWindow;
    private ManualProvisioningWindow? _provisioningWindow;
    private readonly CancellationTokenSource _shutdown = new();
    // An Entra-issued credential renews itself, so it warns only when that renewal is late.
    private readonly DeviceCredentialStore _credentialStore = new(
        renewsAutomatically: () => new EntraEnrollmentPolicyStore().Read().Settings is not null);
    private readonly HttpClient _credentialHttpClient = KeboolaDeviceTokenVerifier.CreateProductionClient();
    private readonly EntraEnrollmentPolicyStore _entraEnrollmentPolicy = new();
    private readonly HttpClient _entraHttpClient = EntraBundleClient.CreateProductionClient();
    private EntraBundleClient? _entraBundleClient;
    private readonly WamEntraTokenSource _entraTokens = new();
    private readonly EntraUserStore _entraUserStore = new(JazzProfileDirectory);
    private readonly AnonymousIdStore _anonymousIdStore = new(JazzProfileDirectory);
    private readonly SignedEnrollmentPolicyStore _signedEnrollmentPolicy = new();
    private ConsentCoordinator? _consent;
    // Shared by the provisioning loop (pool thread) and the tray sign-in (UI thread).
    private readonly object _entraGate = new();
    private int _entraFailures;
    private DateTimeOffset _entraNotBefore = DateTimeOffset.MinValue;
    private string? _lastEntraFailure;
    private int _workAccountSignInRunning;
    private MvpDeliveryTarget? _deliveryTarget;
    /// <summary>The target <see cref="ScheduleExpiryRefreshAsync"/> already has a watch running for,
    /// so a refresh that republishes the same credential cannot start a second one.</summary>
    private MvpDeliveryTarget? _watchedExpiryTarget;
    // Issue #48, §3.5: the stream transport no longer shares _credentialHttpClient. That client's
    // 30-second verify timeout belongs to provisioning; the event stream needs its own transport so
    // EventDeliverySettings.SendCallBudget is the only deadline in force for a /v1/logs POST, and so
    // it structurally cannot follow a redirect (RedirectSafeHttpClient's own remarks).
    private readonly RedirectSafeHttpClient _streamHttpClient = RedirectSafeHttpClient.CreateProduction();
    private readonly CaptureStartupGate _captureStartupGate = new();
    private readonly RecordingModePolicyStore _recordingModePolicyStore = new();

    // The Keboola Storage Files transport (issue #73, widened by issue #84 to narration). The Files
    // client cannot be built over a bare HttpClient (see RedirectSafeHttpClient's remarks on
    // header-leaking redirects), so this is a second, dedicated transport -- never the
    // credential-verification client above. It is shared across every KeboolaFilesClient rebuilt in
    // RefreshScreenshotDelivery AND RefreshNarrationDelivery: UploadAsync does not depend on which
    // Storage credential is currently active, so one transport instance can safely outlive any
    // number of credential rotations and serve both consumers -- named for what it carries, not for
    // which of the two callers happened to be built first.
    private readonly RedirectSafeHttpClient _filesHttpClient = RedirectSafeHttpClient.CreateProduction();
    private readonly ScreenshotDeliveryPresentationTracker _screenshotDeliveryTracker = new();
    // Finding 2 (#74 review, second pass): PrepareScreenshotDelivery pushes through PushIfChanged
    // on a declined prepare, which can happen once per click for an entire unprovisioned session;
    // this publisher is what keeps that from marshalling a redundant tray refresh per click. See
    // its own remarks for why every other call site below keeps pushing unconditionally through
    // the same publisher's Push instead.
    private readonly DeliveryStatusPublisher<ScreenshotDeliveryPresentation> _screenshotStatusPublisher;
    private ScreenshotStagingArea? _screenshotStaging;
    private DeliveryDrainScheduler? _screenshotDeliveryScheduler;
    private ScreenshotDeliveryWorker? _screenshotWorker;
    private ScreenshotDeliveryPreparer? _screenshotPreparer;

    // Durable event spool and OTLP delivery (issue #48). _eventSpool is null only when it could not
    // be constructed (see the narrow try/catch below); a null spool routes SendCapturedEventAsync and
    // ResolveEventDeliveryPresentation to the distinct Unavailable state -- deliberately
    // distinguishable, unlike the screenshot staging area's identical failure mode, because a null
    // event spool means events are produced and discarded, the exact condition this issue exists to
    // make impossible to hide.
    private readonly EventDeliveryPresentationTracker _eventDeliveryTracker = new();
    private readonly DeliveryStatusPublisher<EventDeliveryPresentation> _eventStatusPublisher;
    private EventSpool? _eventSpool;
    private DeliveryDrainScheduler? _eventDeliveryScheduler;
    private EventDeliveryWorker? _eventWorker;

    // Durable narration clip spool and upload-then-emit delivery (issue #84). _narrationSpool is
    // null only when it could not be constructed, exactly like _eventSpool; a null spool routes
    // TakeNarrationCustody and ResolveNarrationDeliveryPresentation to the distinct Unavailable
    // state -- the event precedent, not the screenshot one, because a null narration spool means
    // clips are recorded and never leave.
    private readonly NarrationDeliveryPresentationTracker _narrationDeliveryTracker = new();
    private readonly DeliveryStatusPublisher<NarrationDeliveryPresentation> _narrationStatusPublisher;
    private NarrationSpool? _narrationSpool;
    private DeliveryDrainScheduler? _narrationDeliveryScheduler;
    private NarrationDeliveryWorker? _narrationWorker;
    private NarrationDeliveryStager? _narrationStager;

    /// <summary>
    /// The Storage credential's own expiry as of the last <see cref="RefreshNarrationDelivery"/>,
    /// paired with the client it produced so the two are always swapped together atomically. Read
    /// live against the clock in <see cref="ResolveNarrationDeliveryPresentation"/>, mirroring
    /// <see cref="ScreenshotDeliveryPreparer.IsUsable"/>'s identical live re-check, rather than
    /// trusting a snapshot that would otherwise silently go stale between credential refreshes.
    /// </summary>
    private sealed record NarrationFilesTarget(KeboolaFilesClient Client, DateTimeOffset ExpiresAt);
    private NarrationFilesTarget? _narrationFilesTarget;

    /// <summary>
    /// Serializes every rebuild of the delivery state -- the event target, the screenshot preparer,
    /// the narration client and worker -- against every other one (review finding: a check-then-act
    /// race at <see cref="ScheduleExpiryRefreshAsync"/>'s narration re-check).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="RefreshDeliveryTarget"/> is not a UI-thread method, despite appearances. Startup
    /// and the manual-paste callback do call it on the dispatcher thread, but the provisioning watch
    /// calls it from a thread-pool continuation after a <c>ConfigureAwait(false)</c>, and the expiry
    /// watch calls <see cref="RefreshNarrationDelivery"/> directly from one. The individual field
    /// writes are all volatile, so each is visible -- but the *sequence* was not atomic, and these
    /// fields are only meaningful as a set: a provisioning refresh publishing a fresh client and
    /// worker could interleave with the expiry watch parking the previous one, leaving
    /// <see cref="_narrationFilesTarget"/> from one call paired with <see cref="_narrationWorker"/>
    /// from the other, or a just-provisioned valid credential parked milliseconds after it arrived.
    /// Re-reading the target inside the watch (the previous fix) narrowed that window; it could not
    /// close it, because a window between a read and an unsynchronized write is what the defect is.
    /// </para>
    /// <para>
    /// Held across the whole refresh, which is safe to do from either thread: nothing under it
    /// blocks on the UI thread. The tray pushes go through <see cref="DeliveryStatusPublisher{T}"/>,
    /// whose delegate reaches <c>TrayHost.Marshal</c> -- inline when already on the dispatcher,
    /// <c>BeginInvoke</c> otherwise, never a blocking <c>Invoke</c> -- and the rest is a credential
    /// read, object construction, and a coalesced <c>Nudge</c>. Re-entrancy is relied upon in one
    /// place and only one: <see cref="ScheduleExpiryRefreshAsync"/> runs synchronously up to its
    /// first <c>await</c>, so an already-expired target (the credential-read catch retains the last
    /// good one, which may be past its own expiry) reaches that method's narration re-check on this
    /// thread, still inside this gate. <c>lock</c> admits the same thread again, which is the
    /// correct outcome: that is one thread doing one refresh, not two racing.
    /// </para>
    /// </remarks>
    private readonly object _deliveryRefreshGate = new();

    /// <summary>Constructs <see cref="_screenshotStatusPublisher"/> and
    /// <see cref="_eventStatusPublisher"/>, both of which need to close over <c>this</c> rather than
    /// being independently newable. WPF generates the parameterless <c>App()</c> constructor from
    /// <c>App.xaml</c> (see the generated <c>App.g.cs</c>); this is the one place a hand-written
    /// constructor for this partial class exists, purely to run these two lines before
    /// <see cref="OnStartup"/>.</summary>
    public App()
    {
        _screenshotStatusPublisher = new DeliveryStatusPublisher<ScreenshotDeliveryPresentation>(
            presentation => _host?.SetScreenshotDeliveryStatus(presentation));
        _eventStatusPublisher = new DeliveryStatusPublisher<EventDeliveryPresentation>(
            presentation => _host?.SetStreamingStatus(presentation));
        _narrationStatusPublisher = new DeliveryStatusPublisher<NarrationDeliveryPresentation>(
            presentation => _host?.SetNarrationDeliveryStatus(presentation));
    }

    /// <summary>
    /// Picks the UI language for this process and applies it before any window or tray text exists:
    /// the <c>Language</c> policy value, then the user's choice in Settings, then the Windows display
    /// language. A registry read failure counts as no policy value.
    /// </summary>
    private void ApplyLanguage(Settings settings)
    {
        LanguagePolicyRead policy = new LanguagePolicyStore().Read();
        if (policy.Detail is not null)
        {
            System.Diagnostics.Trace.WriteLine("Jazz: " + policy.Detail);
        }

        _language = UiLanguage.Resolve(policy.Language, settings.Language, CultureInfo.CurrentUICulture);
        CultureInfo culture = CultureInfo.GetCultureInfo(_language.Language);
        UiText.Culture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        CultureInfo.CurrentUICulture = culture;
    }

    /// <inheritdoc />
    /// <remarks>
    /// The user's saved preferences are read here, before anything else exists, because the
    /// exclusion list has to be in force from the first capture of the run. A settings file that
    /// cannot be read never stops startup: the built-in seeds stand in, and the reason travels to
    /// the settings window so it can be shown rather than swallowed.
    /// </remarks>
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        string sid = WindowsIdentity.GetCurrent().User?.Value
            ?? throw new InvalidOperationException("Current user SID is unavailable.");
        var security = new MutexSecurity();
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new MutexAccessRule(
            new SecurityIdentifier(sid),
            MutexRights.FullControl,
            AccessControlType.Allow));
        _instanceMutex = MutexAcl.Create(false, "Global\\JazzCapture." + sid, out _, security);
        try
        {
            _ownsInstanceMutex = _instanceMutex.WaitOne(0);
        }
        catch (AbandonedMutexException)
        {
            // Ownership is recovered; a stale process must not permanently prevent local UI access.
            _ownsInstanceMutex = true;
        }
        if (!_ownsInstanceMutex)
        {
            UserActivation.TryActivateExisting();
            Shutdown();
            return;
        }

        _startupState = new FirstRunStateStore(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Jazz"));
        (Settings settings, HostSettingsLoad load) = Settings.Load();
        _settings = settings;
        ApplyLanguage(settings);

        // #76: the only read of the command line this client performs. LaunchOptions retains
        // nothing it did not recognise (no secret, and nothing else, can travel through it -- see
        // its own remarks), and unknown arguments are ignored rather than fatal. Note that a
        // process that lost the single-instance race above already returned at line 97, before
        // this point exists -- so a switch on a second launch never reaches this resolution at
        // all; it only sends the single word Activate through the one-verb activation pipe
        // (UserActivation.cs:8) and raises the running instance's window, changing nothing about
        // capture.
        LaunchOptions launch = LaunchOptions.Parse(e.Args);

        // KEEP: every process start records. Pause is only for this session — logon, relaunch,
        // and MSI upgrade all clear a persisted pause. Failures here must not abort startup.
        try { _startupState.RecordLastRunVersion(BuildIdentity.ProducerVersion); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        if (settings.Persisted.CaptureAtLaunchPaused)
        {
            try
            {
                HostSettings resumed = CaptureAtLaunchPreference.AfterSuccessfulManualStart(
                    settings.Persisted, automaticStartConfigured: true);
                HostSettingsStore.Save(settings.SettingsFilePath, resumed);
                settings = settings.With(resumed);
                _settings = settings;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }

        // #60: read the managed policy exactly once per process, immediately beside the launch
        // switch it is ranked above -- like the switch, a policy change takes effect at the next
        // launch, not this one. A registry read failure (see CaptureAtLaunchPolicyStore's own
        // remarks) resolves to Absent for that rank rather than throwing, so it can never turn into
        // a startup failure on a machine nobody is sitting at.
        CaptureAtLaunchPolicyRead policyRead = new CaptureAtLaunchPolicyStore().Read();
        _captureAtLaunchPolicy = policyRead.Policy;
        _captureAtLaunchPolicyDetail = policyRead.Detail;
        EffectiveCaptureAtLaunch captureAtLaunch =
            EffectiveCaptureAtLaunch.Resolve(settings.Persisted, launch.CaptureAtLaunch, policyRead.Policy)
            with { Paused = false };

        // The tray icon comes first: the delivery spools and the journal recovery below touch the
        // disk, and on a busy machine the icon used to wait for all of them. The host only needs
        // the settings and the callbacks, which are not invoked before a capture starts, and a
        // capture cannot start before recovery finishes (TrayHost.BeginRecovery).
        RecordingModePolicyRead recordingModePolicy = _recordingModePolicyStore.Read();
        EffectiveRecordingMode initialRecordingMode = EffectiveRecordingMode.Resolve(
            null, recordingModePolicy.Mode);
        _host = new TrayHost(
            settings,
            load.Origin == HostSettingsOrigin.Unreadable ? load.Detail : null,
            null,
            SendCapturedEventAsync,
            PrepareScreenshotDelivery,
            TakeNarrationCustody,
            captureAtLaunchFromLaunchSwitch: launch.CaptureAtLaunch,
            captureAtLaunchPolicy: _captureAtLaunchPolicy,
            captureAtLaunchPolicyDetail: _captureAtLaunchPolicyDetail,
            applyUpdate: release => _ = ApplyMsiUpdateAsync(release),
            initialRecordingMode: initialRecordingMode,
            managedRecordingMode: recordingModePolicy.Mode,
            language: _language);
        _host.BeginRecovery();

        // Constructing the staging area runs its launch cleanup exactly once, here, before any
        // capture can begin: any bytes left on disk from a previous process are garbage by
        // definition (that process's in-memory federation credentials are gone with it), and this
        // is the only call site for it in the whole process lifetime.
        //
        // Finding 1 (#74 review, third pass): this used to run unguarded, so a filesystem or ACL
        // failure here -- e.g. a reparse-point ancestor CurrentUserOnlyAcl.ApplyDirectory rejects,
        // exactly what ScreenshotStagingAreaTests.RedirectedAncestorIsRejectedBeforeDirectoryCreation
        // pins -- aborted the whole process before _host even existed, turning an unavailable
        // *optional* delivery dependency into a total capture outage. Screenshot delivery staging is
        // not a capture dependency any more than a Storage credential is (#62 constraint 4: capture
        // must never be blocked or stopped by a delivery problem), so this is caught narrowly to
        // IOException/UnauthorizedAccessException -- the same pair CurrentUserOnlyAcl.RejectReparse,
        // Directory.CreateDirectory/SetAccessControl, and this type's own CleanAtLaunch already treat
        // as expected filesystem/ACL failures (PathTooLongException, DirectoryNotFoundException, and
        // friends all derive from IOException) -- rather than blanket-caught: anything else escaping
        // from here is a genuine defect and should still crash loudly.
        //
        // Leaving _screenshotStaging null routes every downstream consumer through the exact same
        // null guards a missing/expired Storage credential already relies on:
        // RefreshScreenshotDelivery returns before ever publishing a worker or preparer (both types
        // require a non-null staging area by construction, so neither can exist without one),
        // PrepareScreenshotDelivery's read of the preparer is null-conditional and never calls
        // PrepareAsync, DrainScreenshotDeliveryAsync sees a null worker and reports "nothing due" so
        // DeliveryDrainScheduler parks rather than spins, and ResolveScreenshotDeliveryPresentation
        // returns null so nothing is ever pushed to the tray -- leaving TrayHost's own default
        // ScreenshotDeliveryPresentation (NotProvisioned) on screen, which already renders "not
        // provisioned". That is the same text an absent or expired credential renders; the two
        // failure modes are deliberately left indistinguishable on the tray -- there is no logging
        // framework to record the distinction anywhere else, and a dedicated presentation state for
        // "staging unavailable" is not worth the extra tray vocabulary for a case this narrow. This
        // comment is that decision, recorded once, rather than an unstated coincidence.
        try
        {
            _screenshotStaging = new ScreenshotStagingArea(settings.ScreenshotDelivery);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _screenshotStaging = null;
        }
        _screenshotDeliveryScheduler = new DeliveryDrainScheduler(
            DrainScreenshotDeliveryAsync,
            attempt => ScreenshotUploadRetryPolicy.Delay(
                attempt, ScreenshotUploadRetryPolicy.DrainLoopBackoffIdentity, settings.ScreenshotDelivery));

        // The durable event spool (issue #48). Unlike the screenshot staging area above -- whose
        // failure is deliberately left indistinguishable from a missing credential, per this
        // method's own remarks a few lines up -- an unconstructible event spool leaves the tray on
        // the distinct Unavailable state (see ResolveEventDeliveryPresentation below), because a
        // null event spool means every captured event is silently discarded, exactly the condition
        // this issue exists to make impossible to hide. The narrow catch mirrors the staging area's
        // own: a filesystem/ACL failure here must never turn an optional delivery dependency into a
        // total capture outage (#62 constraint 4).
        //
        // This sits before CaptureJournalRecovery.Recover and therefore before CaptureStartupGate.TryStart
        // further down, so a switch-started capture (#76) can never produce an event before adoption
        // finished. The spool is independent of journal recovery and is not entangled with
        // recovery.NeedsAttention.
        try
        {
            _eventSpool = new EventSpool(settings.EventDelivery);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _eventSpool = null;
        }
        _eventDeliveryScheduler = new DeliveryDrainScheduler(
            DrainEventDeliveryAsync,
            attempt => EventStreamRetryPolicy.Delay(
                attempt, EventStreamRetryPolicy.DrainLoopBackoffIdentity, settings.EventDelivery));

        // The durable narration clip spool (issue #84). Same reasoning, and the same narrow catch,
        // as the event spool immediately above: an unusable spool must never turn an optional
        // delivery dependency into a total capture outage (#62 constraint 4), but unlike the
        // screenshot staging area, a null narration spool routes to the distinct Unavailable tray
        // state rather than reading identically to "not provisioned" -- see
        // ResolveNarrationDeliveryPresentation. This sits before CaptureJournalRecovery.Recover and
        // therefore before CaptureStartupGate.TryStart below, for the identical reason the event
        // spool must: a switch-started capture (#76) can never seal a label before adoption finished.
        try
        {
            _narrationSpool = new NarrationSpool(settings.NarrationDelivery);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _narrationSpool = null;
        }
        _narrationDeliveryScheduler = new DeliveryDrainScheduler(
            DrainNarrationDeliveryAsync,
            attempt => NarrationUploadRetryPolicy.Delay(
                attempt, NarrationUploadRetryPolicy.DrainLoopBackoffIdentity, settings.NarrationDelivery));
        // Gated on the event spool here as well as in RefreshNarrationDelivery (review finding, and
        // a hole in that earlier fix). RefreshNarrationDelivery is reached only through
        // RefreshDeliveryTarget, which an initial credential-store read that throws can skip
        // entirely -- so guarding there alone left the stager live, taking custody of clips whose
        // rows can never be spooled. Constructing it null when the event spool is null closes that
        // path at the source: TakeNarrationCustody then returns false, the engine keeps the event
        // and emits it with no audioFileId, and nothing is uploaded into a dead end. See
        // RefreshNarrationDelivery's own remarks for why uploading in that state is not merely
        // wasteful but unbounded.
        _narrationStager = _eventSpool is null
            ? null
            : new NarrationDeliveryStager(
                _narrationSpool, () => _narrationDeliveryScheduler?.Nudge(), _shutdown.Token);

        // A bookkeeping-only worker exists from startup, before any credential has been read
        // (review finding, and a pre-existing gap rather than one this issue introduced).
        // RefreshNarrationDelivery is the only other place a worker is published, and
        // RefreshDeliveryTarget calls it only when the credential-store read succeeded -- so an
        // initial read that throws left no worker at all. NarrationSpool.EvictExpired runs only
        // from DrainOnceAsync, so in that state nothing would ever apply the byte ceiling or the
        // 48-hour retention to pairs adopted from an earlier process, and their eviction and
        // refusal outcomes would never be reported. The null client parks only the networking half;
        // the bound and its visible tally work from the first pass. A later successful refresh
        // replaces this instance with one that can actually upload.
        if (_narrationSpool is { } narrationSpool)
        {
            _narrationWorker = new NarrationDeliveryWorker(
                null, narrationSpool, TrySpoolNarrationEvent, OnNarrationDeliveryOutcome);

            // And nudged, not merely published (round 5 review finding, completing the fix above
            // rather than adding to it). Publishing this worker restored the bookkeeping half; it
            // did not arrange for anything to actually run it. DeliveryDrainScheduler does nothing
            // until something wakes it, and in the exact state this worker exists for -- an initial
            // credential read that threw, so RefreshNarrationDelivery and its own nudge were
            // skipped -- the two other things that would eventually nudge are both unavailable: a
            // later successful refresh has not happened yet, and a newly staged clip cannot nudge
            // either, because _narrationStager is null whenever the event spool is (see just
            // above), which is the same failure that produces this state. Pairs adopted from an
            // earlier process would then sit past the byte ceiling and the 48-hour retention with
            // nothing applying either, and their evictions unreported, for the whole life of the
            // process. Cheap and coalesced like every other Nudge call site; the drain's own status
            // push is null-safe against the tray host not existing yet.
            _narrationDeliveryScheduler.Nudge();
        }

        _host.SetProvisioningStatus(_credentialStore.Status(DateTimeOffset.UtcNow));

        // Pushed unconditionally, before RefreshDeliveryTarget (review finding): that method only
        // reaches RefreshNarrationDelivery -- the call that would otherwise report Unavailable --
        // when the credential store's own read succeeds (credentialRead), which is skipped entirely
        // on the rare read/parse failure RefreshDeliveryTarget's own catch tolerates. Without this,
        // a narration spool that failed to construct could sit behind the constructor's default
        // NotProvisioned presentation, hiding the one state (Unavailable) issue #84 exists to make
        // impossible to hide, for as long as that read kept failing.
        PushNarrationDeliveryStatus();
        LogRetiredCommandCenterUrl();
        // offline.retentionHours from the device policy replaces the 48-hour event spool bound.
        _host!.OperationsApplied = operations => Volatile.Read(ref _eventSpool)?.SetRetention(
            TimeSpan.FromHours(operations.OfflineRetentionHours));
        // Recordings of a device with Entra ID enrollment belong to the Entra ID account name. The
        // last name is stored, so a capture that starts at launch, before the first token of this
        // run, has it too.
        _entraTokens.SignedInAccountChanged += _entraUserStore.Write;
        _host!.ReadEntraAccount = () => (
            _entraEnrollmentPolicy.Read().Settings is not null,
            _entraTokens.SignedInAccountName ?? _entraUserStore.Read());
        _host!.ReadOrCreateAnonymousId = _anonymousIdStore.ReadOrCreate;
        // Consent comes before the one-time startup decision below: with no valid policy and no
        // stored answer the host records nothing, so the decision finds capture not allowed.
        _consent = new ConsentCoordinator(
            _host!,
            new ConsentTransportRouter(
                () => _entraEnrollmentPolicy.Read().Settings is not null,
                new EntraConsentTransport(
                    _entraEnrollmentPolicy.Read,
                    _entraTokens,
                    _entraHttpClient,
                    () => TryReadCredential()?.DeviceId,
                    BuildIdentity.ProducerVersion,
                    language: _language.Language),
                new SignedConsentTransport(
                    _signedEnrollmentPolicy.Read,
                    new DeviceKeyStore(_credentialStore.SecurityDirectory, () => TryReadCredential()?.DeviceId),
                    SignedConsentTransport.CreateProductionClient(),
                    BuildIdentity.ProducerVersion,
                    language: _language.Language)),
            new FileConsentStorage(JazzProfileDirectory),
            BuildIdentity.ProducerVersion,
            Dispatcher,
            _shutdown.Token);
        _consent.Start();
        RefreshDeliveryTarget();
        _ = ObserveProvisioningAsync(_shutdown.Token);
        // #75 §3: kept, deliberately. Unlike the removed startup call site, this fires only when a
        // person launches JazzCapture.exe a second time while an instance already owns the mutex --
        // a real user action at the machine, not an unattended provisioning step. The process has no
        // main window or taskbar presence, so showing nothing here would leave that person's
        // double-click with no feedback at all.
        _activation = new UserActivation(() => Dispatcher.BeginInvoke(ShowStatus));
        _activation.Start();
        _maintenanceWindow = new MaintenanceShutdownWindow(
            () => _host?.TryPrepareForMaintenance() ?? true,
            () => Dispatcher.BeginInvoke(() => Shutdown()));

        // This is deliberately after both recovery and host construction. Credentials, device
        // bundles and login registration are intentionally absent from the decision: none of them
        // is a capture preference or consent signal. The decision has no retry path, so this is the
        // one and only automatic start attempt in the process. #76: the launch switch is the
        // second input to captureAtLaunch, resolved above, and reaches the gate only through this
        // one call -- there is no other path from LaunchOptions to CaptureStartupGate.
        //
        // Recovery runs on a worker thread so a slow disk cannot delay the tray icon. The gate runs
        // after it, on the dispatcher, so the order is unchanged: recovery, then the one automatic
        // start attempt.
        _ = RecoverThenStartCaptureAsync(settings, _host, captureAtLaunch);

        // #75: this client is deployed through Intune, onto machines nobody is sitting at during
        // provisioning, so no window may appear here. The status window stays one click away on
        // the tray (TrayHost.cs's "Status and onboarding..." item) and on the second-instance
        // activation path above (line 169). Reintroducing a startup call site is a deliberate act,
        // not a default: `FirstRunStateStore.RequiresOnboarding()` -- the API this call site used
        // to gate on -- is gone; see its type summary. `_startupState` is still constructed above
        // because it also carries the update-check throttle the next line reads.
        // Armed from this process start, not the wall clock, so a fleet does not poll in lockstep.
        _ = RunEveryAsync(TimeSpan.FromHours(6), token => CheckForUpdateAsync(_startupState, token), _shutdown.Token);
        string? executablePath = Environment.ProcessPath;
        if (executablePath is not null)
        {
            _ = new TrayIconPromoter(new NotifyIconSettingsRegistry(), _startupState, executablePath)
                .RunAsync(_shutdown.Token);
        }
    }

    /// <summary>
    /// Runs journal recovery off the UI thread, then makes the single automatic capture-start
    /// attempt on the UI thread. A recovery that throws counts as needing attention, so the
    /// automatic start is skipped instead of the failure being lost in a detached task.
    /// </summary>
    private async Task RecoverThenStartCaptureAsync(
        Settings settings, TrayHost host, EffectiveCaptureAtLaunch captureAtLaunch)
    {
        CaptureJournalRecoveryResult recovery;
        try
        {
            recovery = await Task.Run(() => CaptureJournalRecovery.Recover(
                settings.CaptureRoot,
                () => Timestamps.IsoMillisUtc(DateTimeOffset.UtcNow))).ConfigureAwait(true);
        }
        catch (Exception)
        {
            recovery = new CaptureJournalRecoveryResult(0, 0, 1);
        }

        if (_shutdown.IsCancellationRequested || Dispatcher.HasShutdownStarted)
        {
            return;
        }

        host.CompleteRecovery(RecoveryStatus(recovery));
        _captureStartupGate.TryStart(
            _ownsInstanceMutex,
            true,
            recovery.NeedsAttention == 0,
            captureAtLaunch.Enabled,
            captureAtLaunch.Paused,
            host.StartCapture,
            host.CurrentRecordingMode.Mode);
    }

    private async Task ObserveProvisioningAsync(CancellationToken cancellationToken)
    {
        // This is intentionally detached from capture startup: no credential outage may prevent
        // local-first journaling. #60 only needs to place the ACL-protected file at this seam.
        try
        {
            for (int retry = 0; ; retry++)
            {
                ProvisioningIntakeResult result = await _credentialStore.ConsumeProvisioningFileWithDispositionAsync(
                    DeviceCredentialStore.ProvisioningPath,
                    new KeboolaDeviceTokenVerifier(_credentialHttpClient), DateTimeOffset.UtcNow, cancellationToken).ConfigureAwait(false);
                DeviceCredentialStatus status = result.Status;
                // Entra ID enrollment: when the settings are present and no credential is active
                // (or it ends soon), ask the Jazz server for a bundle with the Windows sign-in.
                DateTimeOffset now = DateTimeOffset.UtcNow;
                EntraEnrollmentRead entraRead = _entraEnrollmentPolicy.Read();
                DateTimeOffset notBefore;
                lock (_entraGate) notBefore = _entraNotBefore;
                if (now >= notBefore
                    && entraRead.Settings is { } entra
                    && EntraBundleSchedule.NeedsBundle(TryReadCredential(), now))
                {
                    EntraBundleResult fetched = await EntraClient().FetchAsync(entra, Environment.MachineName, cancellationToken).ConfigureAwait(false);
                    if (fetched.Outcome == EntraBundleOutcome.Received)
                        status = await _credentialStore.AuthorizeAndAcceptManualPasteAsync(
                            fetched.BundleJson!, new KeboolaDeviceTokenVerifier(_credentialHttpClient), DateTimeOffset.UtcNow, cancellationToken).ConfigureAwait(false);
                    RecordEntraAttempt(fetched, status);
                }
                // Keep the reason of the last failed attempt visible until the next attempt, instead
                // of the generic "not provisioned" text the file intake reports in between.
                // Incomplete or invalid Entra settings (for example a missing EntraApiId) are shown,
                // not silently treated as "Entra enrollment is off".
                string? lastFailure;
                lock (_entraGate) lastFailure = _lastEntraFailure;
                string? entraProblem = entraRead.Settings is null ? entraRead.Detail : lastFailure;
                if (entraProblem is not null && status.State is not (DeviceCredentialState.Active or DeviceCredentialState.Expiring))
                    status = new(status.State, entraProblem);
                if (!cancellationToken.IsCancellationRequested && !Dispatcher.HasShutdownStarted)
                    await Dispatcher.InvokeAsync(() => _host?.SetProvisioningStatus(status));
                RefreshDeliveryTarget();
                // Keep watching after success or a hard refusal so a later drop of
                // device-bundle.json is consumed without restarting Jazz. Missing-file and
                // VerificationUnavailable were already Retryable; Completed used to exit the loop.
                await Task.Delay(ProvisioningRetryDelay(retry), cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch
        {
            if (!Dispatcher.HasShutdownStarted)
                await Dispatcher.InvokeAsync(() => _host?.SetProvisioningStatus(new(DeviceCredentialState.Invalid, UiText.Get("App_ProvisioningCheckFailed"))));
        }
    }

    /// <summary>
    /// The capture-path write: spools the event's exact <c>/v1/logs</c> request body durably before
    /// returning, replacing the old in-memory, drop-under-pressure <c>MvpStreamDispatcher.Enqueue</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Runs synchronously on the capture engine's own worker thread, inside the engine's lock.</b>
    /// <c>CaptureEngine.Append</c> invokes the delivery observer only after <c>ResolveObservation</c>
    /// has already put the journal record in the journal buffer (written to disk within one second),
    /// via <c>TrayHost.SendCapturedEvent</c>, which
    /// discards the <see cref="Task"/> this method returns. The journal record is therefore already
    /// recorded before this method ever runs, so nothing here can affect archive truth -- and this
    /// method must never throw, matching the engine's own <c>try { } catch { }</c> around the
    /// observer call.
    /// </para>
    /// <para>
    /// <b>One <see cref="Durability.ReplaceAtomic"/> here is the accepted cost, not an oversight
    /// (R1, #48 plan).</b> <c>CaptureCoordinator</c> drains every observation over a single reader on
    /// an <em>unbounded</em> channel, and <c>windows/README.md</c> already records an accepted
    /// aggregate-unbounded cost for screenshot prepares on this same path. A few kilobytes' atomic
    /// write is cheap and is the same order of magnitude <c>CaptureJournal.AppendWal</c> already pays
    /// twice per observation, on this exact thread -- the alternative (handing the body to a
    /// background worker to write later) would reopen the very loss window issue #48 exists to close.
    /// </para>
    /// <para>
    /// <b>No status push on the success path (R12, #48 plan).</b> The spool's pending count changes
    /// on every event, and pushing a tray refresh here would marshal a dispatcher call per click and
    /// keystroke -- the same trap Finding 2 of the #74 review names for the screenshot path. Only a
    /// refusal or an unavailable spool pushes from here; <see cref="DrainEventDeliveryAsync"/>'s own
    /// post-pass push keeps the tray line current for every <see cref="EventDeliveryWorker"/> outcome
    /// otherwise (see <see cref="OnEventDeliveryOutcome"/>'s own remarks on why that push moved there
    /// instead of firing once per outcome).
    /// </para>
    /// </remarks>
    private Task SendCapturedEventAsync(ActivityEvent activityEvent, SessionContext context)
    {
        if (Volatile.Read(ref _eventSpool) is null)
        {
            PushEventDeliveryStatusIfChanged();
            return Task.CompletedTask;
        }

        try
        {
            if (!TrySpoolEvent(activityEvent, context))
            {
                PushEventDeliveryStatusIfChanged();
            }
        }
        catch
        {
            // TrySpoolEvent threw before ever admitting or refusing this event through EventSpool's
            // own accounting -- an unexpected defect, not a normal refusal -- so nothing in its
            // pending-refusal list will ever report it. Count it directly here instead of letting it
            // vanish: PushEventDeliveryStatusIfChanged alone is not enough, since it coalesces to
            // nothing when the projected presentation has not otherwise changed, and "every loss is
            // visible" is the whole point of this issue. The key is display-safe synthetic text
            // (session id plus sequence), never a real spool key, since none was ever minted.
            _eventDeliveryTracker.OnOutcome(new EventDeliveryOutcomeEvent(
                context.SessionId + "/" + (activityEvent.Sequence?.ToString(CultureInfo.InvariantCulture) ?? "unsequenced"),
                EventDeliveryOutcome.Refused));
            PushEventDeliveryStatus();
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Builds one event's exact <c>/v1/logs</c> request body and spools it durably, nudging the
    /// drain scheduler regardless of outcome. Shared by the capture path
    /// (<see cref="SendCapturedEventAsync"/>) and, through <see cref="TrySpoolNarrationEvent"/>,
    /// by <see cref="NarrationDeliveryWorker"/> on its own background task (issue #84, §3.8(d)).
    /// </summary>
    /// <remarks>
    /// Deliberately does not catch its own exceptions or report any outcome itself: a null
    /// <see cref="_eventSpool"/>, a refusal, and an unexpected throw all need different handling by
    /// different callers -- <see cref="SendCapturedEventAsync"/>'s own accounting is layered on top
    /// of this, and <see cref="TrySpoolNarrationEvent"/> deliberately reports nothing into the
    /// <em>event</em> tracker on either path, so a refusal there keeps the narration clip staged
    /// rather than being double-counted as an abandoned event.
    /// </remarks>
    /// <returns><see langword="true"/> only when <see cref="EventSpool.Spool"/> actually admitted
    /// the body.</returns>
    private bool TrySpoolEvent(ActivityEvent activityEvent, SessionContext context)
    {
        EventSpool spool = Volatile.Read(ref _eventSpool)
            ?? throw new InvalidOperationException("The event spool is unavailable.");

        byte[]? body = null;
        try
        {
            body = Encoding.UTF8.GetBytes(
                OtlpMapper.LogsRequest(new[] { activityEvent }, context).ToJsonString());
            bool admitted = spool.Spool(context.SessionId, activityEvent.Sequence, body) == EventSpoolAdmission.Spooled;

            // Nudge unconditionally, on both outcomes -- not only Spooled. A refusal still leaves
            // EventSpool's own pending-refusal list holding this event, and only the drain worker
            // (via EventDeliveryWorker.DrainOnceAsync, which runs its bookkeeping regardless of
            // whether a usable target exists) ever drains and reports that list; without this nudge,
            // once refusals become the steady state (e.g. persistent deletion debt keeps every new
            // admission refused), nothing would ever wake the worker again and the tray's abandoned
            // tally would stop moving -- the same class of silent loss the ordering fix above closes,
            // just a narrower trigger for it.
            _eventDeliveryScheduler?.Nudge();
            return admitted;
        }
        finally
        {
            if (body is not null)
            {
                CryptographicOperations.ZeroMemory(body);
            }
        }
    }

    /// <summary>
    /// Rebuilds a narration <see cref="ActivityEvent"/> and its <see cref="SessionContext"/> from a
    /// staged <see cref="PendingNarration"/> sidecar, projects the OTLP body, and spools it through
    /// the same <see cref="TrySpoolEvent"/> the capture path uses for every other event. This is the
    /// <c>trySpoolEvent</c> delegate <see cref="NarrationDeliveryWorker"/> is constructed with.
    /// </summary>
    /// <remarks>
    /// <paramref name="pending"/>.<see cref="PendingNarration.FilesId"/> is projected as
    /// <see cref="ActivityEvent.AudioFileId"/> when present, or left <see langword="null"/> --
    /// which <c>OtlpMapper</c> projects as <c>""</c> -- on the amendment-2 terminal-failure path,
    /// where the caller passes a copy with <c>FilesId</c> already nulled out. Runs entirely on
    /// <see cref="NarrationDeliveryWorker"/>'s own background task, never the capture path, and
    /// swallows every exception rather than letting one narration clip's own defect propagate into
    /// the worker's drain loop -- <see cref="TrySpoolEvent"/>'s own remarks explain why no outcome
    /// is reported here on any path: a refusal must keep the clip staged, not be double-counted as
    /// an abandoned <em>event</em>.
    /// </remarks>
    private bool TrySpoolNarrationEvent(PendingNarration pending)
    {
        try
        {
            var activityEvent = new ActivityEvent
            {
                SessionId = pending.SessionId,
                EventId = pending.EventId,
                Sequence = pending.Sequence,
                Timestamp = pending.Timestamp,
                EventType = NarrationAudioV1.EventType,
                Url = CaptureEngine.SessionUrl,
                AudioFileId = pending.FilesId?.ToString(CultureInfo.InvariantCulture),
                LabelId = pending.LabelId,
                Label = pending.Label,
            };
            var context = new SessionContext(
                pending.SessionId,
                pending.TraceId,
                pending.SpanId,
                pending.SessionStartedAt,
                null,
                pending.User,
                pending.InstanceName,
                pending.AreaId,
                pending.AreaName,
                pending.ServiceName,
                pending.CompanyId,
                pending.DeviceId);
            return TrySpoolEvent(activityEvent, context);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Sends one spooled event body, classifying the outcome. Keeps the same
    /// <see cref="Volatile.Read{T}(ref T)"/> plus live expiry re-check shape the previous
    /// <c>ActivityEvent</c>-based overload used, so a credential that lapses mid-drain stops being
    /// used on the very next call rather than only at the next <see cref="RefreshDeliveryTarget"/>.
    /// Returns <see cref="EventSendOutcome.Retry"/> (not a distinct "not provisioned" value) when
    /// there is no usable target, so the entry stays spooled rather than being misclassified as
    /// dropped.
    /// </summary>
    private async Task<EventSendOutcome> DeliverCapturedEventAsync(ReadOnlyMemory<byte> body, CancellationToken cancellationToken)
    {
        MvpDeliveryTarget? target = Volatile.Read(ref _deliveryTarget);
        if (target is null || target.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            return EventSendOutcome.Retry;
        }

        try
        {
            // _settings is frozen once at construction and never replaced (R6, #48 plan) -- unlike
            // Settings.Persisted, which TrayHost replaces in place, EventDelivery is a compiled-in
            // operational bound that cannot change at runtime, so reading it here is safe.
            return await target.Sender.SendBodyAsync(body, _settings!.EventDelivery, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Re-throw rather than reporting a retry (review finding). Swallowing shutdown
            // cancellation here kept EventDeliveryWorker's own cancellation path from running, so a
            // pass already under way would go on calling the sender for every remaining entry and
            // record a retry for each, and DeliveryDrainScheduler.DisposeAsync could only complete
            // once the whole spool had been walked. With the 32 MiB ceiling that is a lot of
            // entries to traverse while the user is waiting for the process to exit. Letting the
            // cancellation propagate aborts the pass at the first entry instead. Nothing is lost by
            // aborting: an entry is only ever removed after a terminal outcome, so everything still
            // spooled is simply picked up by the next launch's adoption.
            throw;
        }
        catch
        {
            return EventSendOutcome.Retry;
        }
    }

    /// <param name="forceRebuild">
    /// Rebuilds the event worker (and so clears any parked <c>_targetKnownRevoked</c> state)
    /// regardless of whether the effective target compares as unchanged. Passed only from
    /// <see cref="ShowProvisioning"/>'s manual-paste callback (review finding): a person pasting a
    /// credential by hand is an explicit, deliberate "try again now" signal, and the effective-target
    /// comparison below only ever looks at the endpoint path and its expiry -- it cannot see a
    /// replacement credential that happens to keep both fields the same (nothing else about a
    /// <see cref="DeviceBundle"/> has any bearing on the event stream's own capability, since the
    /// capability *is* the URL), so a human explicitly asserting "this should work now" must not be
    /// second-guessed by that narrower, automatic-path comparison.
    /// </param>
    private void RefreshDeliveryTarget(bool forceRebuild = false)
    {
        lock (_deliveryRefreshGate)
        {
            RefreshDeliveryTargetCore(forceRebuild);
        }
    }

    /// <summary>The body of <see cref="RefreshDeliveryTarget"/>, split out only so the gate above
    /// reads as one line rather than as another level of indentation over a hundred-odd lines of
    /// remarks. Reach it through that method; see <see cref="_deliveryRefreshGate"/> for why.</summary>
    private void RefreshDeliveryTargetCore(bool forceRebuild)
    {
        MvpDeliveryTarget? previousTarget = Volatile.Read(ref _deliveryTarget);
        DeviceBundle? bundle = null;
        bool credentialRead = false;
        try { DateTimeOffset now = DateTimeOffset.UtcNow; bundle = _credentialStore.Read(); MvpDeliveryTarget? target = bundle is { StreamEndpoint: { } endpoint } activeBundle && Timestamps.TryParseRfc3339(activeBundle.ExpiresAt) is { } expiry && expiry > now ? new MvpDeliveryTarget(new MvpStreamSender(endpoint, _streamHttpClient), expiry, activeBundle) : null; Volatile.Write(ref _deliveryTarget, target); credentialRead = true; }
        catch
        {
            // A transient failure to read or parse the credential store (review finding) must not be
            // confused with "no credential": clearing _deliveryTarget here would make the
            // targetUnchanged comparison below see previousTarget as null on this call, and then --
            // on the very next call, once the exact same still-current bundle reads successfully
            // again -- see that as a *change* from null, rebuilding the worker and resetting a parked
            // _targetKnownRevoked even though nothing about the credential actually changed. Leaving
            // the last successfully read target in place is safe: its own expiry is still checked
            // live by IsDeliveryTargetUsable/DeliverCapturedEventAsync on every use regardless of
            // what happened here.
        }

        // Rebuild the event worker only when the *effective* target actually changed -- not
        // unconditionally on every call (review finding). RefreshDeliveryTarget always constructs a
        // brand-new MvpDeliveryTarget instance even when the underlying bundle is unchanged (e.g.
        // ObserveProvisioningAsync's own retry loop can call this repeatedly while a provisioning
        // *file* read keeps being transiently retryable, with the stored device bundle itself never
        // actually changing), and a fresh EventDeliveryWorker starts with a clean
        // _targetKnownRevoked. Rebuilding on every such call would therefore let a persistently
        // revoked (401/403) credential get re-probed on every one of those checks instead of staying
        // parked until an actual replacement credential is provisioned -- reintroducing, through a
        // different trigger, precisely the "retry a revoked endpoint on a timer" behaviour the
        // 401/403 correction exists to stop. Two targets are compared on the fields that decide the
        // event stream's own capability (the endpoint path and its expiry) rather than by reference
        // or by full record equality: MvpStreamSender has no value equality of its own (a new
        // instance is always constructed), and DeviceBundle's ComponentAccess is a plain list with no
        // value equality either, so comparing either whole object would always report "changed" even
        // for a byte-for-byte-identical re-read.
        MvpDeliveryTarget? currentTarget = Volatile.Read(ref _deliveryTarget);
        bool targetUnchanged = previousTarget is not null && currentTarget is not null
            && previousTarget.ExpiresAt == currentTarget.ExpiresAt
            && string.Equals(previousTarget.Bundle.StreamEndpoint, currentTarget.Bundle.StreamEndpoint, StringComparison.Ordinal);

        // Keep the previous instance when the re-read is equivalent (review finding). This method
        // constructs a brand-new MvpDeliveryTarget on every successful read even when the stored
        // bundle has not changed at all, and the expiry watch below is keyed by object reference, so
        // publishing a fresh instance each time started another watcher each time -- every one of
        // them holding its captured target and async state alive for up to an hour. Reusing the
        // instance makes "unchanged" mean unchanged by reference too, which is what the watch guard
        // and the worker rebuild above both actually want to ask.
        if (targetUnchanged && previousTarget is not null)
        {
            Volatile.Write(ref _deliveryTarget, previousTarget);
            currentTarget = previousTarget;
        }

        EventSpool? spool = Volatile.Read(ref _eventSpool);
        if (forceRebuild || !targetUnchanged || Volatile.Read(ref _eventWorker) is null)
        {
            // Its isTargetUsable and deliver delegates both re-read the current target live rather
            // than closing over this moment's snapshot, so _eventWorker is only null when the spool
            // itself is unavailable -- see ResolveEventDeliveryPresentation for why that is the
            // distinct Unavailable state rather than folded into NotProvisioned.
            Volatile.Write(
                ref _eventWorker,
                spool is null
                    ? null
                    : new EventDeliveryWorker(IsDeliveryTargetUsable, DeliverCapturedEventAsync, spool, OnEventDeliveryOutcome));
        }

        PushEventDeliveryStatus();

        // Nudge unconditionally -- not only when a target now exists (review finding: adoption-time
        // evictions were never drained without credentials). EventSpool.AdoptAtLaunch can populate
        // _pendingEvictions before this method ever first runs (the spool is constructed earlier in
        // OnStartup, independent of provisioning), and EventDeliveryWorker.DrainOnceAsync deliberately
        // performs its bookkeeping -- draining both pending lists -- even when IsDeliveryTargetUsable
        // says no target exists (see that type's own remarks): only the networking half is gated on
        // provisioning. Nudging only when a target existed, as this used to, left a relaunch with no
        // credential yet unable to ever drain those startup eviction notifications until an unrelated
        // event was captured or provisioning later succeeded -- hiding the sticky undelivered tally
        // for exactly as long as the machine stayed unprovisioned, the ordinary case #53 scope 4
        // describes. This also still covers the original reason this nudge exists: a credential that
        // becomes usable again, including the very first successful provisioning, must wake the
        // scheduler so anything spooled during an outage or before first provisioning drains promptly.
        // Cheap and coalesced like every other Nudge() call site, so there is no cost to doing this on
        // every refresh regardless of outcome.
        _eventDeliveryScheduler?.Nudge();

        // Wake once more, right around this target's own expiry (review finding): once the spool is
        // caught up and idle, nothing else calls RefreshDeliveryTarget or nudges the scheduler again
        // on its own -- ObserveProvisioningAsync's loop returns after the first successful
        // provisioning read, and DeliveryDrainScheduler goes idle once nothing is due -- so, with no
        // new event ever captured and no new provisioning event ever arriving, the tray could keep
        // showing whatever it last rendered (e.g. "up to date") long after this exact credential's
        // own ExpiresAt has actually passed. This watch's only job is to refresh the presentation at
        // that moment; IsDeliveryTargetUsable already blocks any send once expired regardless.
        //
        // Started only for a target this method has not already watched (review finding). Two paths
        // used to start a redundant one: a credential-store read that throws leaves _deliveryTarget
        // pointing at the same instance, and ObserveProvisioningAsync calls this method on every
        // retryable provisioning failure, so a persistent read or ACL failure accumulated one hourly
        // task per retry; and, before the reuse above, every successful re-read published a new
        // instance and so started another watcher for the very same credential. Guarding by reference
        // closes both: a watcher exists for exactly the target currently published, and a genuinely
        // new credential still gets its own.
        if (Volatile.Read(ref _deliveryTarget) is { } scheduledTarget
            && !ReferenceEquals(Volatile.Read(ref _watchedExpiryTarget), scheduledTarget))
        {
            Volatile.Write(ref _watchedExpiryTarget, scheduledTarget);
            _ = ScheduleExpiryRefreshAsync(scheduledTarget, _shutdown.Token);
        }

        // Screenshot delivery has its own routing (the Storage token and stack URL, not the OTLP
        // stream endpoint), so it is refreshed independently of whether streaming itself is usable
        // -- a bundle with no streamEndpoint at all must still provision screenshot delivery.
        // Only when the credential store was actually read (review finding). On a throw, `bundle`
        // is still null while the catch above deliberately retains the last good event target -- so
        // passing that null on would have replaced the screenshot preparer with no target at all,
        // letting a transient store or parse failure disable screenshot delivery even though the
        // very same failure is explicitly tolerated for event delivery one block up. Skipping the
        // refresh leaves the preparer exactly as it was, which is the same "keep the last good
        // thing" posture, applied to the other half. The next successful read refreshes both.
        if (credentialRead)
        {
            // Stamped as company.id / area.id / device.id on the next capture session's records.
            _host?.SetEnrolledScope(bundle?.CompanyId, bundle?.AreaId, bundle?.DeviceId);
            RefreshScreenshotDelivery(bundle);
            RefreshNarrationDelivery(bundle);
        }
    }

    /// <summary>
    /// Waits until <paramref name="target"/>'s own <see cref="MvpDeliveryTarget.ExpiresAt"/> passes,
    /// then refreshes the tray presentation -- see <see cref="RefreshDeliveryTarget"/>'s own remarks
    /// for why nothing else would otherwise do this once the spool is caught up and idle. Waits in
    /// bounded increments, never more than an hour at a time, rather than one
    /// <see cref="Task.Delay(TimeSpan, CancellationToken)"/> for the whole span: a device bundle's
    /// lifetime is not bounded by this type, and a single delay longer than roughly 24.8 days would
    /// throw. Exits without pushing anything the moment a *later* <see cref="RefreshDeliveryTarget"/>
    /// call has already replaced <paramref name="target"/> with a different instance -- that call's
    /// own push already covers whatever changed, and this stale watch's job is therefore already
    /// done.
    /// </summary>
    /// <remarks>
    /// <b>Also an hourly bookkeeping heartbeat while parked (review finding).</b> A worker parked by
    /// <see cref="EventDeliveryWorker"/>'s own <c>_targetKnownRevoked</c> (a 401/403) returns "nothing
    /// due" from every subsequent pass, so <see cref="DeliveryDrainScheduler"/> goes idle with no
    /// scheduled wake of its own. If capture then stops producing new events too -- nothing else ever
    /// calls <see cref="EventSpool.EvictExpired"/> again -- entries could in principle sit past
    /// <see cref="EventDeliverySettings.SpoolRetention"/> with their eviction never reported until an
    /// unrelated event is captured or the credential is refreshed. Nudging on every wait iteration
    /// here, not only at the very end, gives the drain loop a bounded (at most hourly) chance to run
    /// its bookkeeping regardless of capture activity, for as long as this exact target remains live.
    /// </remarks>
    private async Task ScheduleExpiryRefreshAsync(MvpDeliveryTarget target, CancellationToken cancellationToken)
    {
        TimeSpan maximumWait = TimeSpan.FromHours(1);
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                // Checked before the delay too, not only after (a review-suggested tightening): a
                // superseded watch should recognize that on its very first chance to run rather than
                // only after its own hour-long wait. RefreshDeliveryTarget no longer mints a fresh
                // MvpDeliveryTarget for an unchanged bundle, and only starts a watch for a target it
                // is not already watching, so the redundant-watch-per-retry case this originally
                // guarded cannot arise any more. This stays as the cheap backstop for the case that
                // still can: a genuinely new credential supersedes an older watch that is mid-wait.
                if (!ReferenceEquals(Volatile.Read(ref _deliveryTarget), target))
                {
                    return;
                }

                TimeSpan remaining = target.ExpiresAt - DateTimeOffset.UtcNow;
                if (remaining <= TimeSpan.Zero)
                {
                    break;
                }

                await Task.Delay(remaining < maximumWait ? remaining : maximumWait, cancellationToken)
                    .ConfigureAwait(false);

                // The heartbeat nudge (see this method's own remarks): cheap and coalesced like every
                // other Nudge() call site, so there is no cost to doing this on every wait iteration.
                _eventDeliveryScheduler?.Nudge();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        // Guarded explicitly rather than relying on the loop's own condition to have caught
        // shutdown (a review-found edge case): if the delay above happens to complete at the exact
        // instant _shutdown.Cancel() runs, the while condition could still read false and fall
        // through here during OnExit. Today that would still be harmless (Nudge short-circuits once
        // disposed, and _host is already null by the time this could run), but this makes it
        // intentional rather than merely accidental ordering.
        if (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        if (ReferenceEquals(Volatile.Read(ref _deliveryTarget), target))
        {
            PushEventDeliveryStatus();
            _eventDeliveryScheduler?.Nudge();

            // Also refresh narration (review finding, Copilot round 2): RefreshNarrationDelivery's
            // KeboolaFilesClient is built from the very same DeviceBundle.ExpiresAt this watch is
            // keyed on, but nothing else re-checks it live the way IsDeliveryTargetUsable and
            // ScreenshotDeliveryPreparer.IsUsable both do for their own credentials -- so, without
            // this call, a worker built from a bundle that only ever expires (no replacement ever
            // provisioned) would keep retrying every not-yet-uploaded clip against a now-expired
            // Storage token indefinitely, one live HTTP round trip per attempt, rather than parking
            // the same way event/screenshot delivery already do.
            //
            // Guarded on _narrationFilesTarget's own expiry, not merely on _deliveryTarget still
            // referencing target (round 3 review finding): the two checks used to be treated as
            // equivalent because both credentials come from the same DeviceBundle.ExpiresAt, but
            // this watch runs on a background task with no lock between reading that reference and
            // writing here, so a real provisioning event on the UI thread (RefreshDeliveryTarget,
            // publishing a fresh, valid narration client) can land in the narrow window after this
            // watch's ReferenceEquals check already passed and before this call runs. Re-checking
            // the narration target's own expiry right here makes the call idempotent and
            // self-verifying: it only ever parks a client that is still, at this exact moment,
            // actually expired, so a fresh concurrent replacement is never clobbered, and nothing is
            // rebuilt or nudged needlessly when narration was already parked.
            //
            // Taken under the gate rather than merely re-read (round 4 review finding): re-reading
            // is still a check-then-act, and this method runs on a thread-pool thread while a
            // provisioning refresh can be running the opposite way on another. Narrowing a race is
            // not closing it. See <see cref="_deliveryRefreshGate"/>'s own remarks.
            lock (_deliveryRefreshGate)
            {
                if (Volatile.Read(ref _narrationFilesTarget) is { } narrationTarget
                    && narrationTarget.ExpiresAt <= DateTimeOffset.UtcNow)
                {
                    RefreshNarrationDelivery(bundle: null);
                }
            }
        }
    }

    /// <summary>
    /// Rebuilds the Files transport and the capture-path preparer whenever the credential changes.
    /// This is the seam <see cref="RefreshDeliveryTarget"/> already exists for; screenshot delivery
    /// reuses it rather than inventing a second one. On any failure -- an invalid bundle, an
    /// unexpected exception -- this leaves the preparer's client null rather than let the exception
    /// escape: capture must never be blocked or stopped by a delivery credential problem. The
    /// published worker does not follow the preparer's client one-for-one, though: see the Finding 1
    /// remarks below on why a lapsed credential retains the previous worker instead.
    /// </summary>
    private void RefreshScreenshotDelivery(DeviceBundle? bundle)
    {
        ScreenshotStagingArea? staging = _screenshotStaging;
        if (staging is null || _settings is null)
        {
            // Startup ordering guard: never observed on the documented startup path (the staging
            // area and settings are both in place before the first RefreshDeliveryTarget call), but
            // a missing dependency must fail safe -- no client, no preparer -- rather than throw.
            return;
        }

        KeboolaFilesClient? client = null;
        DateTimeOffset expiresAt = DateTimeOffset.MinValue;
        try
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (bundle is not null && Timestamps.TryParseRfc3339(bundle.ExpiresAt) is { } expiry && expiry > now)
            {
                client = new KeboolaFilesClient(bundle, _filesHttpClient, _settings.ScreenshotDelivery);
                expiresAt = expiry;
            }
        }
        catch { client = null; }

        // Finding 1 (#74 review, second pass): a lapsed or absent Storage credential must stop
        // new prepares only, not draining. KeboolaFilesClient.UploadAsync never sends
        // X-StorageApi-Token -- it PUTs to GCS with the short-lived federation bearer captured at
        // prepare time (see KeboolaFilesClient's own remarks) -- so a worker built around an
        // older client, whose Storage token has since expired, can still drain every entry
        // already staged until each entry's own bearer runs out. The only two routes on that
        // client that do send the Storage token, PrepareAsync and DeleteAsync, are reached
        // exclusively through ScreenshotDeliveryPreparer (see the fresh instance published just
        // below), never through the worker published here -- DrainScreenshotDeliveryAsync only
        // ever calls ScreenshotDeliveryWorker.DrainOnceAsync, which only ever calls UploadAsync
        // -- and the preparer re-checks expiresAt itself on every call, so it already stops
        // issuing new prepares the moment the credential lapses. There is therefore no path left
        // for the retained client's now-invalid token to ever reach the wire. Publish null only
        // when there has never been a worker at all: with nothing ever provisioned, nothing could
        // ever have been staged either, so there is nothing left to retain.
        ScreenshotDeliveryWorker? worker = client is not null
            ? new ScreenshotDeliveryWorker(client, staging, OnScreenshotDeliveryOutcome)
            : Volatile.Read(ref _screenshotWorker);
        Volatile.Write(ref _screenshotWorker, worker);
        // ScreenshotDeliveryPreparer.Prepare re-checks expiresAt against its own clock on every
        // call rather than trusting this snapshot indefinitely -- see its remarks -- so there is no
        // periodic refresh to add here even though this is the only place expiresAt is threaded in.
        Volatile.Write(
            ref _screenshotPreparer,
            new ScreenshotDeliveryPreparer(
                client, staging, _settings.ScreenshotDelivery, NudgeScreenshotDelivery, _shutdown.Token, expiresAt));
        PushScreenshotDeliveryStatus();

        // Defect B (#74 review): a credential that becomes usable again -- including the very
        // first successful provisioning -- must wake the scheduler so anything staged before the
        // outage retries promptly, rather than depending on some later screenshot's own nudge or
        // (per Defect A's fix) on a drain-loop backoff that may not even be running. Nudging
        // unconditionally whenever a worker now exists, rather than only on a null-to-non-null
        // transition, is deliberate: Nudge() is cheap, non-blocking, and nudges coalesce, so there
        // is no benefit to tracking the transition just to skip a redundant one. This also covers
        // the retained-worker case above: a credential that just lapsed still has a worker (the
        // retained one), and nudging it promptly drains whatever can still upload on its old
        // federation bearers rather than waiting for the scheduler's own idle backoff.
        if (worker is not null)
        {
            _screenshotDeliveryScheduler?.Nudge();
        }
    }

    /// <summary>
    /// Rebuilds the Files transport-backed narration worker and stager whenever the credential
    /// changes (issue #84). The seam is the same <see cref="RefreshDeliveryTarget"/> already exists
    /// for; narration delivery reuses it exactly as screenshot delivery does.
    /// </summary>
    /// <remarks>
    /// Unlike <see cref="RefreshScreenshotDelivery"/>, a lapsed credential does <b>not</b> retain
    /// the previous worker's client here: narration's prepare happens on this worker's own
    /// background task, at drain time, not on the capture path at stage time, so there is no staged
    /// federation bearer anywhere that a retained client's now-invalid Storage token could still
    /// serve. A null client simply means <see cref="NarrationDeliveryWorker"/> retries every
    /// not-yet-uploaded clip until a fresh credential arrives -- see that type's own remarks on why
    /// this does not block an already-stamped clip from still reaching the event spool regardless.
    /// </remarks>
    private void RefreshNarrationDelivery(DeviceBundle? bundle)
    {
        NarrationSpool? spool = _narrationSpool;
        if (spool is null || _settings is null)
        {
            return;
        }

        // No event spool means no narration delivery at all (review finding), not narration
        // delivery that uploads into a dead end.
        //
        // The event spool is where a narration row ultimately goes, and it is constructed once at
        // startup; if that failed, it is null for the whole process and TrySpoolNarrationEvent can
        // never succeed. Publishing a worker with a usable Files client anyway would put every clip
        // through the full custody path: withheld from the delivery observer, prepared, uploaded,
        // and durably stamped -- and only then refused. A stamped entry is deliberately excluded
        // from both of NarrationSpool's eviction sweeps, because its Files object is already
        // committed and its row must still go out, so those entries would then accumulate with no
        // bound able to reclaim them, each one leaving an orphaned object in Keboola Files that
        // nothing will ever reference. Capture would be paying to fill a spool that cannot drain.
        //
        // Declining here instead means the engine keeps the event and emits it through the ordinary
        // observer with no audioFileId, exactly as it does when custody is refused for any other
        // reason -- one already-handled, already-counted path rather than a second, silent one. The
        // tray shows Unavailable, which is the state that exists to say precisely this.
        if (Volatile.Read(ref _eventSpool) is null)
        {
            // Decline custody and networking -- but keep a worker, with a null client (review
            // finding: an earlier version of this guard returned early and published none, which
            // fixed the unbounded upload accumulation and broke the bookkeeping that bounds the
            // spool). NarrationSpool.EvictExpired runs only from DrainOnceAsync, and that method is
            // deliberately built to do its bookkeeping whether or not a usable client exists -- its
            // own remarks say so, for exactly this class of reason. With no worker at all, pairs
            // already adopted from a previous process would outlive the 48-hour retention entirely
            // and their eviction and refusal outcomes would go unreported until some later process
            // happened to start with a healthy event spool.
            //
            // A null client parks the networking half and nothing else, which is precisely the
            // shape wanted here: nothing is uploaded into a dead end, nothing is stamped, no Files
            // object is orphaned -- and the bound and its visible tally keep working.
            Volatile.Write(ref _narrationFilesTarget, null);
            Volatile.Write(ref _narrationWorker, new NarrationDeliveryWorker(
                null, spool, TrySpoolNarrationEvent, OnNarrationDeliveryOutcome));
            Volatile.Write(ref _narrationStager, null);
            PushNarrationDeliveryStatus();
            _narrationDeliveryScheduler?.Nudge();
            return;
        }

        KeboolaFilesClient? client = null;
        DateTimeOffset expiresAt = DateTimeOffset.MinValue;
        try
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (bundle is not null && Timestamps.TryParseRfc3339(bundle.ExpiresAt) is { } expiry && expiry > now)
            {
                client = new KeboolaFilesClient(bundle, _filesHttpClient, ToNarrationBudgets(_settings.NarrationDelivery));
                expiresAt = expiry;
            }
        }
        catch
        {
            client = null;
        }

        Volatile.Write(ref _narrationFilesTarget, client is not null ? new NarrationFilesTarget(client, expiresAt) : null);

        var worker = new NarrationDeliveryWorker(client, spool, TrySpoolNarrationEvent, OnNarrationDeliveryOutcome);
        Volatile.Write(ref _narrationWorker, worker);
        PushNarrationDeliveryStatus();

        // Mirrors Defect B's fix for screenshot delivery: a credential that becomes usable again --
        // including the very first successful provisioning -- must wake the scheduler so anything
        // staged before the outage retries promptly.
        _narrationDeliveryScheduler?.Nudge();
    }

    private static FilesCallBudgets ToNarrationBudgets(NarrationDeliverySettings settings) =>
        new(settings.PrepareBudget, settings.UploadCallBudget, settings.PrepareCleanupBudget);

    /// <summary>Matches <see cref="EngineConfig.NarrationDeliveryHandler"/>'s shape via
    /// <see cref="TrayHost"/>'s own adapter. Reads the current stager fresh on every call, exactly
    /// like <see cref="PrepareScreenshotDelivery"/> reads the current preparer, and returns
    /// <see langword="false"/> when narration delivery is not wired up at all (the stager is
    /// constructed unconditionally in <see cref="OnStartup"/>, so this is only ever null before that
    /// point -- included for symmetry and safety, not because it is expected to fire).</summary>
    private bool TakeNarrationCustody(ArtifactDeliveryDescriptor descriptor, ActivityEvent activityEvent, SessionContext context) =>
        Volatile.Read(ref _narrationStager)?.TryTakeCustody(descriptor, activityEvent, context) ?? false;

    /// <summary>The scheduler's stable drain delegate for narration. Reads the current worker fresh
    /// on every call, matching <see cref="DrainScreenshotDeliveryAsync"/>'s and
    /// <see cref="DrainEventDeliveryAsync"/>'s identical pattern.</summary>
    private async Task<TimeSpan?> DrainNarrationDeliveryAsync(CancellationToken cancellationToken)
    {
        NarrationDeliveryWorker? worker = Volatile.Read(ref _narrationWorker);
        if (worker is null)
        {
            return null;
        }

        TimeSpan? next = await worker.DrainOnceAsync(cancellationToken).ConfigureAwait(false);
        PushNarrationDeliveryStatusIfChanged();
        return next;
    }

    /// <summary>Folds one drain-pass outcome into the session's running sticky tally. Deliberately
    /// does not push the tray itself, for the identical reason <see cref="OnEventDeliveryOutcome"/>
    /// does not -- <see cref="DrainNarrationDeliveryAsync"/> already pushes once per pass, after
    /// every outcome of that pass has already been folded in here.</summary>
    private void OnNarrationDeliveryOutcome(NarrationDeliveryOutcomeEvent outcome) =>
        _narrationDeliveryTracker.OnOutcome(outcome);

    /// <summary>Unconditional refresh, used by every call site driven by a real state transition (a
    /// credential refresh) rather than a per-pass hot path.</summary>
    private void PushNarrationDeliveryStatus() =>
        _narrationStatusPublisher.Push(ResolveNarrationDeliveryPresentation());

    /// <summary>Coalescing refresh for <see cref="DrainNarrationDeliveryAsync"/>'s own per-pass push,
    /// for the identical reason <see cref="PushEventDeliveryStatusIfChanged"/> exists.</summary>
    private void PushNarrationDeliveryStatusIfChanged() =>
        _narrationStatusPublisher.PushIfChanged(ResolveNarrationDeliveryPresentation());

    /// <summary>
    /// Resolves the current tray presentation for narration delivery. Returns
    /// <see cref="NarrationDeliveryPresentationState.Unavailable"/> when the spool itself could not
    /// be constructed -- deliberately distinguishable, unlike the screenshot staging failure mode,
    /// for the identical reason <see cref="ResolveEventDeliveryPresentation"/>'s own remarks give.
    /// </summary>
    private NarrationDeliveryPresentation ResolveNarrationDeliveryPresentation()
    {
        NarrationSpool? spool = Volatile.Read(ref _narrationSpool);
        if (spool is null)
        {
            return new NarrationDeliveryPresentation(NarrationDeliveryPresentationState.Unavailable, 0);
        }

        // A null *event* spool is the same condition wearing a different hat (review finding): the
        // narration spool may be perfectly healthy, but a narration row's only destination is the
        // event spool, so if that never constructed, nothing recorded here can ever leave either.
        // RefreshNarrationDelivery declines custody entirely in that state rather than uploading
        // into a dead end, and this is the line that says so on the tray -- without it the row
        // would read "up to date" while narration was silently not being delivered at all, which is
        // precisely the reading Unavailable exists to prevent.
        if (Volatile.Read(ref _eventSpool) is null)
        {
            return new NarrationDeliveryPresentation(
                NarrationDeliveryPresentationState.Unavailable, spool.Status.PendingCount);
        }

        // The Storage credential, not the OTLP stream target: narration uploads to Keboola Files
        // exactly like screenshot delivery does, over a completely independent credential from the
        // event stream's.
        bool provisioned = Volatile.Read(ref _narrationFilesTarget) is { } filesTarget
            && filesTarget.ExpiresAt > DateTimeOffset.UtcNow;
        return _narrationDeliveryTracker.Resolve(provisioned, spool.Status.PendingCount, spool.AnyRetrying);
    }

    /// <summary>Matches <see cref="EngineConfig.ScreenshotDeliveryPreparer"/>'s shape. Always reads
    /// the current preparer rather than closing over one built at capture-start time, so a
    /// credential that arrives (a new preparer published by <see cref="RefreshScreenshotDelivery"/>)
    /// or expires mid-capture (the same preparer's own live clock check in
    /// <see cref="ScreenshotDeliveryPreparer.Prepare"/>) takes effect on the very next
    /// screenshot.</summary>
    /// <remarks>
    /// Finding 2 (#74 review, second pass): a declined prepare -- most commonly a credential that
    /// expired mid-session -- used to leave the tray showing whatever it last rendered, often "up to
    /// date", indefinitely: nothing else calls <see cref="PushScreenshotDeliveryStatus"/> on this
    /// path, only <see cref="NudgeScreenshotDelivery"/> after a *successful* stage. This method now
    /// pushes on every decline too, but through <see cref="DeliveryStatusPublisher{T}.PushIfChanged(T)"/>
    /// rather than an unconditional push, since this runs on the capture path and a screenshot-bearing
    /// observation can occur once per click -- see that type's own remarks. This method runs inside
    /// the capture engine's own lock (<c>CaptureEngine.ObserveWithArtifact</c>), so every failure here
    /// is swallowed exactly like every other delivery side effect on this path: capture must never be
    /// blocked or stopped by a tray refresh.
    /// </remarks>
    private string? PrepareScreenshotDelivery(ArtifactDeliveryDescriptor descriptor)
    {
        string? filesId = Volatile.Read(ref _screenshotPreparer)?.Prepare(descriptor);
        if (filesId is null)
        {
            try { PushScreenshotDeliveryStatusIfChanged(); }
            catch { /* capture must never be blocked or stopped by a delivery status push */ }
        }

        return filesId;
    }

    /// <summary>The scheduler's stable drain delegate. Reads the current worker fresh on every call
    /// -- exactly the same Volatile-read pattern as <see cref="DeliverCapturedEventAsync"/> -- so a
    /// credential that disappears between one drain pass and the next simply pauses draining
    /// (nothing to upload to) rather than throwing. Returns <see langword="null"/> ("nothing due")
    /// when there is no worker, matching <see cref="ScreenshotDeliveryWorker.DrainOnceAsync"/>'s own
    /// "nothing staged" result rather than a zero delay that would spin the scheduler.</summary>
    private Task<TimeSpan?> DrainScreenshotDeliveryAsync(CancellationToken cancellationToken)
    {
        ScreenshotDeliveryWorker? worker = Volatile.Read(ref _screenshotWorker);
        return worker is null ? Task.FromResult<TimeSpan?>(null) : worker.DrainOnceAsync(cancellationToken);
    }

    /// <summary>Wakes the background uploader after a successful stage, and refreshes the tray line
    /// so a newly staged screenshot is reflected without waiting for its first drain outcome.</summary>
    private void NudgeScreenshotDelivery()
    {
        _screenshotDeliveryScheduler?.Nudge();
        PushScreenshotDeliveryStatus();
    }

    /// <summary>Folds one drain-pass outcome into the session's running tally and refreshes the tray
    /// line. Runs on the background delivery worker's own task, not the UI thread; <see
    /// cref="TrayHost.SetScreenshotDeliveryStatus"/> marshals onward exactly as
    /// <see cref="TrayHost.SetStreamingStatus"/> already does for arbitrary caller threads.</summary>
    private void OnScreenshotDeliveryOutcome(ScreenshotDeliveryOutcomeEvent outcome)
    {
        _screenshotDeliveryTracker.OnOutcome(outcome);
        PushScreenshotDeliveryStatus();
    }

    /// <summary>Unconditional refresh, used by every call site driven by a real state transition
    /// (a credential refresh, a successful stage, a drain outcome) rather than a per-click hot
    /// path -- see <see cref="DeliveryStatusPublisher{T}"/>'s own remarks for why those do
    /// not need <see cref="PushScreenshotDeliveryStatusIfChanged"/>'s coalescing.</summary>
    private void PushScreenshotDeliveryStatus()
    {
        if (ResolveScreenshotDeliveryPresentation() is { } presentation)
        {
            _screenshotStatusPublisher.Push(presentation);
        }
    }

    /// <summary>Coalescing refresh for <see cref="PrepareScreenshotDelivery"/>'s declined-prepare
    /// path (Finding 2, #74 review, second pass): pushes only when the projected presentation
    /// differs from whatever was last pushed by either this method or <see cref="PushScreenshotDeliveryStatus"/>.
    /// See <see cref="DeliveryStatusPublisher{T}"/> for why that single shared baseline can
    /// never go stale.</summary>
    private void PushScreenshotDeliveryStatusIfChanged()
    {
        if (ResolveScreenshotDeliveryPresentation() is { } presentation)
        {
            _screenshotStatusPublisher.PushIfChanged(presentation);
        }
    }

    private ScreenshotDeliveryPresentation? ResolveScreenshotDeliveryPresentation()
    {
        ScreenshotStagingArea? staging = _screenshotStaging;
        if (staging is null)
        {
            return null;
        }

        // Read live from the preparer rather than a snapshot bool cached at the last
        // RefreshScreenshotDelivery: ScreenshotDeliveryPreparer.IsUsable re-checks the credential's
        // expiry against the current clock, so an expired Storage token stops reading as
        // "provisioned" the next time anything pushes a status update, without a polling timer
        // (Defect C, #74 review).
        bool provisioned = Volatile.Read(ref _screenshotPreparer)?.IsUsable ?? false;
        int pending = staging.Status.PendingCount;
        return _screenshotDeliveryTracker.Resolve(provisioned, pending);
    }

    /// <summary>The scheduler's stable drain delegate for events. Reads the current worker fresh on
    /// every call -- exactly the same Volatile-read pattern as <see cref="DrainScreenshotDeliveryAsync"/>
    /// -- so a spool that disappears (it cannot, once constructed, but the pattern matches) simply
    /// pauses draining rather than throwing. Returns <see langword="null"/> ("nothing due") when
    /// there is no worker, matching <see cref="ScreenshotDeliveryWorker.DrainOnceAsync"/>'s own
    /// "nothing staged" result. The worker's own <see cref="IsDeliveryTargetUsable"/> check is what
    /// parks the pass -- without ever touching the spool -- when there is no usable target right
    /// now.</summary>
    /// <remarks>
    /// <b>Refreshes the tray after every pass, not only through a per-key outcome (review findings:
    /// a live target-usability check that flips with nothing to report).</b> A credential expiring
    /// between drain passes, or a pass parking because no usable target exists, can occur with
    /// nothing in <see cref="EventSpool"/>'s two pending lists to drain and no send outcome to
    /// report that pass -- <see cref="OnEventDeliveryOutcome"/> is then never called at all, and
    /// without this the tray could keep showing a stale <c>sending N</c>/<c>retrying N</c>
    /// indefinitely, since <see cref="RefreshDeliveryTarget"/> only runs on an actual provisioning
    /// change, not on a timer. This scheduler tick is exactly the seam <see cref="DeliveryDrainScheduler"/>
    /// already calls on every pass, due or backoff-driven, so pushing here catches that transition
    /// without a new per-item outcome type or a polling timer of its own; <see cref="ResolveEventDeliveryPresentation"/>
    /// re-reads the delivery target and the spool live, so this is always current as of the moment
    /// it runs. This call is now this pass's <em>only</em> tray push -- see
    /// <see cref="OnEventDeliveryOutcome"/>'s own remarks on why an unconditional per-outcome push was
    /// removed from there (a review finding: it could marshal one dispatcher operation per event in
    /// an eviction or refusal burst) -- so this one call also carries that responsibility for a pass
    /// with outcomes, not only for the outcome-free transitions this remark was originally about.
    /// </remarks>
    /// <remarks>
    /// <b><see cref="PushEventDeliveryStatusIfChanged"/>, not an unconditional push (fix for a
    /// regression the fix above introduced, found in review).</b> <see cref="SendCapturedEventAsync"/>
    /// nudges the scheduler unconditionally on every captured event (R12's own comment there), and
    /// while the scheduler is idle -- exactly the unprovisioned case, the ordinary one #53 scope 4
    /// describes -- a nudge starts a brand new pass immediately. An unconditional push here would
    /// therefore marshal a <c>TrayHost.RefreshStatus</c> call, which does its own filesystem I/O, once
    /// per captured event on such a machine: precisely the per-keystroke cost R12 exists to avoid,
    /// reintroduced one level removed. Coalescing through the shared baseline still pushes on every
    /// *actual* transition (an expiry, a park, a resume), which is the only thing this fix needs.
    /// </remarks>
    private async Task<TimeSpan?> DrainEventDeliveryAsync(CancellationToken cancellationToken)
    {
        EventDeliveryWorker? worker = Volatile.Read(ref _eventWorker);
        if (worker is null)
        {
            return null;
        }

        TimeSpan? next = await worker.DrainOnceAsync(cancellationToken).ConfigureAwait(false);
        PushEventDeliveryStatusIfChanged();
        return next;
    }

    /// <summary>Live re-check of the current delivery target's existence and expiry, passed to
    /// <see cref="EventDeliveryWorker"/> as its <c>isTargetUsable</c> delegate. An expired or revoked
    /// credential must stop networking without deleting evidence (#48 plan §2.4, §4): checking this
    /// fresh on every drain pass, rather than only when <see cref="RefreshDeliveryTarget"/> last ran,
    /// is what makes that live.</summary>
    private bool IsDeliveryTargetUsable() =>
        Volatile.Read(ref _deliveryTarget) is { } target && target.ExpiresAt > DateTimeOffset.UtcNow;

    /// <summary>
    /// Folds one drain-pass outcome into the session's running sticky tally. Runs on the background
    /// delivery worker's own task, not the UI thread, once per outcome <c>EventDeliveryWorker.Report</c>
    /// raises -- which, for one <see cref="EventDeliveryWorker.DrainOnceAsync"/> pass, can be every
    /// entry in a large eviction or refusal burst, not just one.
    /// </summary>
    /// <remarks>
    /// <b>Deliberately does not push the tray itself (fix for a review finding, otherwise real).</b>
    /// This used to call <see cref="PushEventDeliveryStatus"/> -- an unconditional push -- after every
    /// single call, and <see cref="TrayHost.SetStreamingStatus"/> marshals onward via
    /// <c>BeginInvoke</c>, which returns to its caller (this method, by way of
    /// <c>EventDeliveryWorker.Report</c>) before the marshaled action has actually run on the UI
    /// thread. Because <see cref="EventDeliveryWorker.DrainOnceAsync"/> calls
    /// <c>EventDeliveryWorker.Report</c> synchronously and sequentially for every evicted, refused, or
    /// terminally-classified entry in one pass, that unconditional push queued one dispatcher
    /// operation per event -- and at the amended 32 MiB / 48 hour bounds, an eviction or refusal burst
    /// on an unprovisioned machine is the *ordinary* case (see
    /// <see cref="EventDeliveryPresentationTracker"/>'s own remarks), not a rare edge case, so this
    /// could grow or starve the dispatcher queue during exactly the condition this issue's bounds are
    /// sized for. Only <see cref="_eventDeliveryTracker"/>'s in-memory tally -- which must count every
    /// one of those outcomes for the sticky <c>N undelivered</c> line to be correct -- is updated here;
    /// <see cref="DrainEventDeliveryAsync"/> already calls <see cref="PushEventDeliveryStatusIfChanged"/>
    /// exactly once after <see cref="EventDeliveryWorker.DrainOnceAsync"/> returns, which reads the
    /// tally *after* every outcome of the pass has already been folded into it here, so the tray still
    /// reflects the pass's final state -- just as one coalesced refresh instead of one per event.
    /// </remarks>
    private void OnEventDeliveryOutcome(EventDeliveryOutcomeEvent outcome) =>
        _eventDeliveryTracker.OnOutcome(outcome);

    /// <summary>Unconditional refresh, used by every call site driven by a real state transition (a
    /// credential refresh, a drain outcome) rather than a per-event hot path -- see
    /// <see cref="PushEventDeliveryStatusIfChanged"/> for the capture-path coalescing counterpart.</summary>
    private void PushEventDeliveryStatus() => _eventStatusPublisher.Push(ResolveEventDeliveryPresentation());

    /// <summary>Coalescing refresh for <see cref="SendCapturedEventAsync"/>'s own failure paths (a
    /// refusal, or an unavailable spool) -- both of which can occur once per captured event, so this
    /// pushes only when the projected presentation differs from whatever was last pushed by either
    /// this method or <see cref="PushEventDeliveryStatus"/>. See <see cref="DeliveryStatusPublisher{T}"/>
    /// for why that single shared baseline can never go stale.</summary>
    private void PushEventDeliveryStatusIfChanged() => _eventStatusPublisher.PushIfChanged(ResolveEventDeliveryPresentation());

    /// <summary>
    /// Resolves the current tray presentation for event delivery. Returns
    /// <see cref="EventDeliveryPresentationState.Unavailable"/> when the spool itself could not be
    /// constructed -- deliberately distinguishable, unlike the identical screenshot staging failure
    /// mode (see <see cref="OnStartup"/>'s own remarks, at both the staging and the spool
    /// construction sites, on why those two are treated differently): a null event spool means
    /// events are produced and discarded, the exact condition issue #48 exists to make impossible to
    /// hide.
    /// </summary>
    private EventDeliveryPresentation ResolveEventDeliveryPresentation()
    {
        EventSpool? spool = Volatile.Read(ref _eventSpool);
        if (spool is null)
        {
            return new EventDeliveryPresentation(EventDeliveryPresentationState.Unavailable, 0);
        }

        // Read the target live, exactly like ResolveScreenshotDeliveryPresentation reads the
        // preparer's IsUsable live, so an expired credential stops reading as provisioned the next
        // time anything pushes a status update, without a polling timer.
        MvpDeliveryTarget? target = Volatile.Read(ref _deliveryTarget);
        bool provisioned = target is not null && target.ExpiresAt > DateTimeOffset.UtcNow;
        return _eventDeliveryTracker.Resolve(provisioned, spool.Status.PendingCount, spool.AnyRetrying);
    }

    internal static string? RecoveryStatus(CaptureJournalRecoveryResult recovery)
    {
        if (recovery.NeedsAttention > 0)
        {
            return UiText.Get("App_RecoveryNeedsAttention");
        }

        // A normal recovery is local housekeeping, not a user-visible error. Surface only journals
        // that were deliberately left untouched and need an operator's attention.
        return null;
    }

    /// <summary>
    /// The person asks for the Windows account dialog once, for example when the silent path needs a
    /// consent or the machine is not joined to Entra ID. The result replaces the provisioning status.
    /// </summary>
    private EntraBundleClient EntraClient() =>
        LazyInitializer.EnsureInitialized(ref _entraBundleClient, () => new EntraBundleClient(_entraHttpClient, _entraTokens));

    /// <summary>One attempt's result decides the retry time and the reason the tray keeps showing.</summary>
    private void RecordEntraAttempt(EntraBundleResult fetched, DeviceCredentialStatus status)
    {
        lock (_entraGate)
        {
            if (status.State is DeviceCredentialState.Active or DeviceCredentialState.Expiring && fetched.Outcome == EntraBundleOutcome.Received)
            {
                _entraFailures = 0;
                _entraNotBefore = DateTimeOffset.MinValue;
                _lastEntraFailure = null;
            }
            else
            {
                _entraNotBefore = DateTimeOffset.UtcNow + EntraBundleSchedule.RetryAfter(fetched.Outcome, _entraFailures++);
                _lastEntraFailure = fetched.Outcome == EntraBundleOutcome.Received ? status.Reason : fetched.Reason;
            }
        }
    }

    internal async void SignInWithWorkAccount()
    {
        // One dialog at a time: a second click while a sign-in runs does nothing.
        if (Interlocked.CompareExchange(ref _workAccountSignInRunning, 1, 0) != 0) return;
        try
        {
            EntraEnrollmentRead entraRead = _entraEnrollmentPolicy.Read();
            if (entraRead.Settings is not { } entra)
            {
                _host?.SetProvisioningStatus(new(_credentialStore.State(DateTimeOffset.UtcNow),
                    entraRead.Detail ?? UiText.Get("App_WorkAccountNotConfigured")));
                return;
            }

            // The foreground window at the click is the parent of the WAM dialog. This was checked on
            // a Windows 11 device; an app-owned hidden window is an open alternative.
            EntraBundleResult fetched = await EntraClient().FetchAsync(entra, Environment.MachineName, _shutdown.Token, GetForegroundWindow());
            DeviceCredentialStatus status = fetched.Outcome == EntraBundleOutcome.Received
                ? await _credentialStore.AuthorizeAndAcceptManualPasteAsync(
                    fetched.BundleJson!, new KeboolaDeviceTokenVerifier(_credentialHttpClient), DateTimeOffset.UtcNow, _shutdown.Token)
                : new(_credentialStore.State(DateTimeOffset.UtcNow), fetched.Reason);
            RecordEntraAttempt(fetched, status);
            _host?.SetProvisioningStatus(status);
            RefreshDeliveryTarget(forceRebuild: true);
            _consent?.RefreshSoon();
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _host?.SetProvisioningStatus(new(DeviceCredentialState.Invalid, UiText.Format("App_WorkAccountSignInFailedFormat", ex.GetType().Name)));
        }
        finally
        {
            Volatile.Write(ref _workAccountSignInRunning, 0);
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    private DeviceBundle? TryReadCredential()
    {
        try { return _credentialStore.Read(); }
        catch (DeviceCredentialStoreException) { return null; }
    }

    internal static TimeSpan ProvisioningRetryDelay(int retry)
        => TimeSpan.FromSeconds(Math.Min(60, 1 << Math.Min(6, Math.Max(0, retry))));

    internal void ShowStatus()
    {
        if (_startupState is null) return;

        // TrayHost replaces its own _settings in place on every preference change -- OpenSettings
        // (TrayHost.cs:428), the stop-pause transition (:298), the manual-start resume (:570, both
        // through :583), and the standalone screenshots/narration toggles (:611, :651) -- while
        // this._settings is frozen once at line 103 and never updated again. This window renders
        // both the capture-at-launch preference those first three change and the Modalities line
        // the last two change, so reading the frozen snapshot would make either one lie the moment
        // a user has touched any of them. Every one of those paths and this method run on the WPF
        // UI thread, so there is no race here.
        Settings settings = _host?.CurrentSettings ?? _settings ?? new Settings();
        // The device policy can turn screenshots or narration off; the Modalities line must say so.
        if (_host?.CurrentOperations is { } operations)
        {
            settings = settings with
            {
                ScreenshotsEnabled = settings.ScreenshotsEnabled && operations.CaptureScreenshots,
                NarrationEnabled = settings.NarrationEnabled && operations.CaptureNarration,
            };
        }

        // #76 (plan R3): this window must see the same effective value CaptureStartupGate saw,
        // not the raw persisted settings pair -- otherwise a switch-started launch renders "does
        // not start by itself" while it is recording, reintroducing exactly the defect #75 closed.
        // TrayHost.CurrentCaptureAtLaunch recomputes from its own live _settings plus the launch
        // switch fixed at construction; falling back to a fresh Resolve with no switch matches
        // this method's own pre-existing "no host yet" fallback above.
        EffectiveCaptureAtLaunch captureAtLaunch = _host?.CurrentCaptureAtLaunch
            ?? EffectiveCaptureAtLaunch.Resolve(settings.Persisted, launchSwitchPresent: false, _captureAtLaunchPolicy);
        string projectInfo;
        try { projectInfo = OnboardingWindowContent.DescribeProject(_credentialStore.Read()); }
        catch (DeviceCredentialStoreException) { projectInfo = UiText.Get("App_ProjectUnreadable"); }
        // In anonymous mode the person sees their own ID, so they can ask for a copy or deletion.
        projectInfo = OnboardingWindowContent.WithAnonymousId(
            projectInfo,
            _host?.CurrentOperations.RecordingIdentity == RecordingIdentityMode.Anonymous ? _anonymousIdStore.ReadOrCreate() : null);
        if (_statusWindow is null || !_statusWindow.IsLoaded)
        {
            _statusWindow = new OnboardingWindow(
                _startupState.Acknowledge, settings, captureAtLaunch, projectInfo);
            _statusWindow.Closed += (_, _) => _statusWindow = null;
            _statusWindow.Show();
        }
        else
        {
            // The window is modeless (Show, not ShowDialog): a user can leave it open and then
            // change the capture-at-launch checkbox in Settings, or stop/start a capture, before
            // opening it again from the tray or via second-instance activation. Without
            // re-resolving here, IsLoaded is already true and this method would fall straight
            // through to Activate(), leaving the window showing whatever was true when it was
            // first constructed. This makes every ShowStatus() call current as of the moment it
            // runs; it deliberately does not push updates into a window that is already the
            // frontmost, visible one and is never reopened -- doing that would mean wiring a
            // settings-changed callback out of TrayHost, which the plan scopes this change away
            // from ("No other TrayHost change" beyond CurrentSettings), and would be the same kind
            // of continuously-live line the plan's own non-goals already declined to add here.
            // That gap is the qualification pass's to catch, not this accessor's.
            _statusWindow.Refresh(settings, captureAtLaunch, projectInfo);
        }
        _statusWindow.Activate();
    }

    internal void ShowProvisioning()
    {
        if (_provisioningWindow is null || !_provisioningWindow.IsLoaded)
        {
            _provisioningWindow = new ManualProvisioningWindow(async (text, cancellationToken) =>
            {
                DeviceCredentialStatus status = await _credentialStore.AuthorizeAndAcceptManualPasteAsync(
                    text, new KeboolaDeviceTokenVerifier(_credentialHttpClient), DateTimeOffset.UtcNow, cancellationToken);
                _host?.SetProvisioningStatus(status);
                // forceRebuild: a person pasting a credential by hand is an explicit "try again now"
                // signal -- see RefreshDeliveryTarget's own remarks on why the automatic comparison
                // must not be allowed to second-guess it.
                RefreshDeliveryTarget(forceRebuild: true);
                return status;
            });
            _provisioningWindow.Closed += (_, _) => _provisioningWindow = null;
            _provisioningWindow.Show();
        }
        _provisioningWindow.Activate();
    }

    private static string JazzProfileDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Jazz");

    /// <summary>
    /// The command-center URL and <c>client-policy.json</c> are retired: the Jazz server sends those
    /// settings in the device policy. A value left in the registry is ignored.
    /// </summary>
    private void LogRetiredCommandCenterUrl()
    {
        CommandCenterUrlRead read = _commandCenterUrlPolicyStore.Read();
        if (read.Url is not null || read.Detail is not null)
        {
            System.Diagnostics.Trace.WriteLine(
                "Jazz: the CommandCenterUrl registry value is ignored. Recording, update and exclusion settings come from the Jazz server.");
        }
    }

    private static async Task RunEveryAsync(
        TimeSpan period,
        Func<CancellationToken, Task> work,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await work(cancellationToken).ConfigureAwait(false);
                await Task.Delay(period, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private async Task CheckForUpdateAsync(FirstRunStateStore state, CancellationToken cancellationToken)
    {
        using var client = new GitHubUpdateClient(state, cadence: TimeSpan.Zero);
        await new AutomaticUpdateCheck(
            () => _host?.AutoUpdateAllowed ?? true,
            client.CheckAsync,
            async release =>
            {
                if (_host is null) return;
                await Dispatcher.InvokeAsync(() =>
                {
                    _host?.SetAvailableRelease(release);
                    _host?.ShowUpdateBalloon(release);
                    _host?.BeginAutomaticUpdate();
                });
                await ApplyMsiUpdateAsync(release);
            }).RunAsync(cancellationToken);
    }

    private async Task ApplyMsiUpdateAsync(AvailableRelease release)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("JazzCapture/" + BuildIdentity.ProducerVersion);
            string updates = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Jazz",
                "updates");
            MsiUpdateApplyResult result = await new MsiUpdateApplier()
                .ApplyAsync(release, updates, http, _shutdown.Token)
                .ConfigureAwait(false);
            if (Dispatcher.HasShutdownStarted) return;
            await Dispatcher.InvokeAsync(() =>
            {
                if (result.Started) _host?.ReportUpdateStarted();
                else _host?.ReportUpdateFailed(result.Error ?? UiText.Get("Update_Failed"));
            });
        }
        catch (Exception exception) when (
            exception is HttpRequestException or IOException or UnauthorizedAccessException or TaskCanceledException)
        {
            if (Dispatcher.HasShutdownStarted) return;
            await Dispatcher.InvokeAsync(() => _host?.ReportUpdateFailed(UiText.Get("Update_DownloadFailed")));
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// <b>No event or narration drain at shutdown, deliberately (#48 plan §3.6(h); #84 plan §2.7).</b>
    /// Every spooled event's bytes, and every staged narration pair (including any already-stamped
    /// Files id), are already durable by the time <see cref="SendCapturedEventAsync"/> or
    /// <see cref="NarrationSpool.Stage"/>/<see cref="NarrationSpool.TryStampFilesId"/> returned, so
    /// there is nothing to flush here -- unlike a confirmed-archive delivery, which has no
    /// equivalent durability guarantee before shutdown. Shutdown is therefore strictly faster than
    /// before either change, and neither <c>OrderlyCaptureCompletion.TryCommit</c> nor
    /// <c>MaintenanceCaptureSession</c> needs to know either spool exists.
    /// </remarks>
    protected override void OnExit(ExitEventArgs e)
    {
        // Cancelled first, and before anything else below: ScreenshotDeliveryPreparer checks this
        // token up front and returns null immediately once it is set, so no new screenshot is
        // prepared or staged once shutdown has begun.
        _shutdown.Cancel();

        // Disposing each scheduler cancels its own drain-loop token and joins whatever drain pass is
        // currently in flight before returning. That must happen, and complete, before either
        // transport is disposed further down -- otherwise a send already in flight could hit a
        // disposed transport instead of observing cancellation cleanly.
        _screenshotDeliveryScheduler?.Dispose();
        _screenshotDeliveryScheduler = null;
        _eventDeliveryScheduler?.Dispose();
        _eventDeliveryScheduler = null;
        // No narration drain at shutdown, deliberately -- exactly like the event spool above: every
        // staged pair (and every stamped Files id) is already durable by the time Stage or
        // TryStampFilesId returned, so there is nothing here to flush either.
        _narrationDeliveryScheduler?.Dispose();
        _narrationDeliveryScheduler = null;

        _host?.Dispose();
        _host = null;
        _maintenanceWindow?.Dispose();
        _maintenanceWindow = null;
        _statusWindow?.Close();
        _statusWindow = null;
        _provisioningWindow?.Close();
        _provisioningWindow = null;
        _activation?.Dispose();
        _activation = null;
        if (_ownsInstanceMutex) _instanceMutex?.ReleaseMutex();
        _instanceMutex?.Dispose();
        _instanceMutex = null;
        _shutdown.Dispose();
        _credentialHttpClient.Dispose();
        _entraHttpClient.Dispose();
        // Safe now: all three schedulers above have already joined any drain pass that was in
        // flight, so nothing can still be calling through any transport. _filesHttpClient now covers
        // both screenshot and narration delivery (issue #84).
        _filesHttpClient.Dispose();
        _streamHttpClient.Dispose();
        base.OnExit(e);
    }
}
