using System.IO;
using JazzCaptureCore;
using JazzCaptureCore.Accessibility;
using JazzCaptureCore.Audio;

namespace JazzCapture;

/// <summary>
/// The frozen host configuration: everything the tray host and the capture pipeline need that is not
/// a compile-time constant of the wire contract. Values live here rather than being scattered as
/// literals through the capture code, so a later settings UI (out of MVP scope) can populate the same
/// record.
/// </summary>
/// <remarks>
/// The denylist seeds the applications a passive whole-desktop capture must never record — password
/// managers and the OS credential surfaces. It is expressed as case-insensitive substrings matched
/// against the resolved application identity (AUMID or executable path).
/// </remarks>
public sealed record Settings
{
    /// <summary>Directory that receives exported <c>.jazz-archive</c> containers for delivery.</summary>
    public string QueueDirectory { get; init; } =
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Jazz",
            "queue");

    /// <summary>Directory that holds the capture root: journal claim, archives, review decisions.</summary>
    public string CaptureRoot { get; init; } =
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Jazz",
            "captures");

    /// <summary>
    /// The Windows login name. Projected as <c>enduser.id</c>, except on a device with Entra ID
    /// enrollment; see <see cref="RecordingUser"/>.
    /// </summary>
    public string User { get; init; } = Environment.UserName;

    /// <summary>The recording machine, projected as <c>host.name</c>.</summary>
    public string InstanceName { get; init; } = Environment.MachineName;

    /// <summary>Version of this capture client, written to the archive manifest.</summary>
    public string ProducerVersion { get; init; } = BuildIdentity.ProducerVersion;

    /// <summary>
    /// The exclusions a profile starts with, before the user has saved any of their own. They cover
    /// the common Windows credential surfaces and the best-known password managers, and each is a
    /// short fragment that <see cref="ApplicationDenylist"/> matches anywhere inside the resolved
    /// identity — so <c>1password</c> excludes that application wherever it happens to be installed.
    /// </summary>
    /// <remarks>
    /// These apply only to a profile with no settings file. Once the user has saved an exclusion
    /// list, that list is the whole truth and these are never consulted again; see
    /// <see cref="HostSettingsStore"/>.
    /// </remarks>
    public static readonly IReadOnlyList<string> SeedExcludedApplications = new[]
    {
        "1password",
        "bitwarden",
        "keepass",
        "lastpass",
        "dashlane",
        "credentialuibroker", // the Windows credential prompt host
        "consent.exe", // UAC consent UI
        "logonui.exe",
    };

    /// <summary>Full path of the document the user's preferences are persisted in.</summary>
    public string SettingsFilePath { get; init; } =
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Jazz",
            HostSettingsStore.FileName);

    /// <summary>
    /// Applications the policy never records, as the user has configured them. Matched
    /// case-insensitively as substrings of the resolved application identity.
    /// </summary>
    /// <remarks>
    /// Frozen into the capture policy when a capture starts, and recorded in the archive as
    /// <c>capturePolicy.excludedApplications</c>. Editing this between captures is the point of the
    /// settings window; editing it during one would make that declaration a lie, so the window
    /// refuses.
    /// </remarks>
    public IReadOnlyList<string> ExcludedApplications { get; init; } =
        ApplicationDenylist.Normalize(SeedExcludedApplications);

    /// <summary>
    /// Whether each resolved click is briefly outlined on screen, so the user can see what the
    /// client recorded. Off by default; the settings window turns it on.
    /// </summary>
    public bool HighlightClicks { get; init; } = HostSettingsStore.DefaultHighlightClicks;

    /// <summary>Shortest interval between two emitted scroll samples.</summary>
    public TimeSpan ScrollThrottle { get; init; } = TimeSpan.FromMilliseconds(800);

    /// <summary>
    /// Shortest interval between two pointer-gesture screenshots. A gesture inside it is still
    /// recorded, without a picture.
    /// </summary>
    public TimeSpan ScreenshotThrottle { get; init; } = TimeSpan.FromMilliseconds(800);

    /// <summary>How long the resolver waits for one UI Automation round trip before giving up.</summary>
    public TimeSpan UiaTimeout { get; init; } = TimeSpan.FromMilliseconds(300);

    /// <summary>
    /// How long a page-URL or selection read is paused after its provider answers slowly or badly,
    /// and how much failure history is kept.
    /// </summary>
    /// <remarks>
    /// A pause starts at 30 seconds and doubles with each consecutive failure up to five minutes, so
    /// a browser that stalls once loses its page address for half a minute rather than for the rest
    /// of the day, while one that keeps stalling costs a slow click at most every five minutes. Up
    /// to 256 windows (URL) or processes (selection) are tracked, and history nobody has touched for
    /// 30 minutes is forgotten. See <see cref="LookupQuarantine{TKey}"/>.
    /// </remarks>
    public LookupQuarantineOptions UiaLookupQuarantine { get; init; } = new(
        initialBackoff: TimeSpan.FromSeconds(30),
        maxBackoff: TimeSpan.FromMinutes(5),
        capacity: 256,
        idleRetention: TimeSpan.FromMinutes(30));

    /// <summary>
    /// Interval of the capability re-poll and hook watchdog. A hook that has not reported liveness
    /// within this window while input is known to be occurring is re-armed.
    /// </summary>
    public TimeSpan HeartbeatInterval { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>Longest clipboard payload read for a paste, before sanitization to 200 characters.</summary>
    public int MaxClipboardChars { get; init; } = 4000;

    /// <summary>
    /// Whether a completed click, drag or context menu captures the focused window.
    /// </summary>
    /// <remarks>
    /// On by default: a process recording without pictures is a list of control names, and the whole
    /// point of the archive is that someone can see what the user saw. The tray menu turns it off for
    /// the next capture and remembers that choice across restarts; the capture then declares no
    /// <c>screenshots</c> modality and reports <c>screen.capture</c> as disabled by policy rather
    /// than failed.
    /// </remarks>
    public bool ScreenshotsEnabled { get; init; } = HostSettingsStore.DefaultScreenshotsEnabled;

    /// <summary>
    /// Whether the microphone records think-aloud narration for the length of each declared label.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Off until the user says otherwise, then remembered.</b> The default is off because a
    /// microphone is a larger consent step than a screenshot — a recording of a room can contain a
    /// colleague or a phone call nobody in it agreed to — and because Windows, unlike macOS, puts up
    /// no per-application microphone prompt for the operating system to ask on the client's behalf.
    /// See <see cref="HostSettingsStore.DefaultNarrationEnabled"/>. But that argument is about the
    /// first answer, not about every answer: once the user has decided, re-asking each launch buys
    /// nothing and costs friction, so the choice is persisted alongside the exclusion list, as the
    /// macOS client persists its own.
    /// </para>
    /// <para>
    /// Like <see cref="ScreenshotsEnabled"/>, this is read once when a capture starts and frozen into
    /// the policy the archive declares; the tray refuses to change it mid-recording.
    /// </para>
    /// </remarks>
    public bool NarrationEnabled { get; init; } = HostSettingsStore.DefaultNarrationEnabled;

    /// <summary>
    /// Whether this user explicitly chose automatic local capture on launch. The unmanaged default
    /// is off. Managed policy will later override this effective value without changing startup
    /// sequencing.
    /// </summary>
    public bool CaptureAtLaunchEnabled { get; init; } = HostSettingsStore.DefaultCaptureAtLaunchEnabled;

    /// <summary>Whether the user paused automatic capture by stopping a prior capture.</summary>
    public bool CaptureAtLaunchPaused { get; init; } = HostSettingsStore.DefaultCaptureAtLaunchPaused;

    public bool SuppressVoicePrompt { get; init; } = HostSettingsStore.DefaultSuppressVoicePrompt;

    public int VoiceConsentEpoch { get; init; } = HostSettingsStore.DefaultVoiceConsentEpoch;

    /// <summary>The UI language the user chose: <c>auto</c> or a language code. A policy value outranks it.</summary>
    public string Language { get; init; } = HostSettingsStore.DefaultLanguage;

    /// <summary>
    /// Largest audio payload one narration clip may reach, in bytes of the archived 16 kHz mono PCM.
    /// </summary>
    /// <remarks>
    /// The bound exists because a label is a task step by intent and an open-ended interval by
    /// mechanism: nothing stops a user from declaring one and going to lunch, and linear PCM
    /// accumulates at <see cref="NarrationWave.BytesPerSecond"/> bytes a second whether or not anyone
    /// is speaking. Half an hour is far longer than any think-aloud step and still an archive
    /// artifact of a size a machine can hold. Reaching it stops the recorder rather than the disk:
    /// the clip is sealed with what it has and its declared interval ends where its audio does.
    /// </remarks>
    public int NarrationClipByteCeiling { get; init; } = NarrationWave.BytesPerSecond * 60 * 30;

    /// <summary>
    /// The operational bounds for prepare-early screenshot delivery to Keboola Files: the
    /// capture-path prepare budget, the background upload's attempt count and backoff, the GCS
    /// upload call budget, and the staging area's retention. See
    /// <see cref="ScreenshotDeliverySettings"/> for why each bound exists.
    /// </summary>
    public ScreenshotDeliverySettings ScreenshotDelivery { get; init; } = new();

    /// <summary>
    /// The operational bounds for the durable event spool and its OTLP delivery to the legacy
    /// Keboola Data Stream sink: the spool directory, its byte ceiling and retention window, the
    /// per-event body size ceiling, the send call budget, and the retry backoff. See
    /// <see cref="EventDeliverySettings"/> for why each bound exists and the accepted consequence of
    /// its two amended-down bounds.
    /// </summary>
    public EventDeliverySettings EventDelivery { get; init; } = new();

    /// <summary>
    /// The operational bounds for the durable narration clip spool and its upload-then-emit delivery
    /// to Keboola Files: the spool directory, its clip and total byte ceilings, its 48-hour
    /// retention, the prepare/upload budgets, and the retry backoff. See
    /// <see cref="NarrationDeliverySettings"/> for why each bound exists and the accepted
    /// consequence of the two size/retention bounds. Issue #84.
    /// </summary>
    public NarrationDeliverySettings NarrationDelivery { get; init; } = new();

    /// <summary>The subset of this configuration that is written to disk and survives a restart.</summary>
    public HostSettings Persisted =>
        new(ExcludedApplications, HighlightClicks, NarrationEnabled, ScreenshotsEnabled,
            CaptureAtLaunchEnabled, CaptureAtLaunchPaused, SuppressVoicePrompt, VoiceConsentEpoch, Language);

    /// <summary>Returns a copy with the persisted preferences replaced.</summary>
    /// <param name="persisted">The preferences as loaded from, or about to be written to, disk.</param>
    public Settings With(HostSettings persisted)
    {
        ArgumentNullException.ThrowIfNull(persisted);

        return this with
        {
            ExcludedApplications = ApplicationDenylist.DistinctCovering(persisted.ExcludedApplications),
            HighlightClicks = persisted.HighlightClicks,
            NarrationEnabled = persisted.NarrationEnabled,
            ScreenshotsEnabled = true,
            CaptureAtLaunchEnabled = persisted.CaptureAtLaunchEnabled,
            CaptureAtLaunchPaused = persisted.CaptureAtLaunchPaused,
            SuppressVoicePrompt = persisted.SuppressVoicePrompt,
            VoiceConsentEpoch = persisted.VoiceConsentEpoch,
            Language = persisted.Language,
        };
    }

    /// <summary>
    /// Builds the host configuration for this run: the compiled-in defaults, with the user's saved
    /// preferences applied over them.
    /// </summary>
    /// <returns>The configuration, and how its preferences were obtained.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// A compiled-in <see cref="ScreenshotDelivery"/>, <see cref="EventDelivery"/>, or
    /// <see cref="NarrationDelivery"/> bound is invalid.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// The compiled-in <see cref="ScreenshotDelivery"/> staging directory, the
    /// <see cref="EventDelivery"/> spool directory, or the <see cref="NarrationDelivery"/> spool
    /// directory, is invalid.
    /// </exception>
    public static (Settings Settings, HostSettingsLoad Load) Load()
    {
        var defaults = new Settings();
        HostSettingsLoad load = HostSettingsStore.Load(
            defaults.SettingsFilePath,
            SeedExcludedApplications);
        Settings settings = defaults.With(load.Settings);
        settings.ScreenshotDelivery.Validate();
        settings.EventDelivery.Validate();
        settings.NarrationDelivery.Validate();
        return (settings, load);
    }
}
