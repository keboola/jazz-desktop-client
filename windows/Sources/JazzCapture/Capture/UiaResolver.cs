using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Threading;
using JazzCaptureCore;
using JazzCaptureCore.Accessibility;
using JazzCaptureCore.Screen;
using JazzCapture.Interop;

namespace JazzCapture.Capture;

/// <summary>How a click-target resolution ended.</summary>
public enum UiaStatus
{
    /// <summary>A foreign element was resolved.</summary>
    Resolved,

    /// <summary>The point is over this capture client's own window; the event is a desktop-client gap.</summary>
    OwnWindow,

    /// <summary>No foreign window or element was found; the caller falls back to the foreground app.</summary>
    NoTarget,
}

/// <summary>A resolved click target and its owning process.</summary>
/// <param name="Role">The control-type programmatic name, used for both <c>tag</c> and <c>role</c>.</param>
/// <param name="Name">The accessible name.</param>
/// <param name="HelpText">Help text, used when the name is empty.</param>
/// <param name="Value">The element value (from the Value property).</param>
/// <param name="AutomationId">The automation id (focus identity, never emitted).</param>
/// <param name="IsPassword">Whether the element is a password field.</param>
/// <param name="Bounds">The element rectangle, or <see langword="null"/> when unavailable.</param>
/// <param name="ProcessId">The owning process id.</param>
/// <param name="WindowHandle">The owning top-level window.</param>
/// <param name="RawDocumentUrl">
/// The document URL exactly as the provider reported it, before
/// <see cref="ObservedDocumentUrl.Sanitize"/>. Raw on purpose: the resolver's job is observation, and
/// the one place that decides what may be recorded is the sanitizer.
/// </param>
/// <param name="SelectedText">
/// The element's current text selection, raw, or <see langword="null"/> when there is none, the
/// element cannot have one, or the read was skipped. Distinct from <paramref name="Value"/>: the
/// value is everything the element holds, the selection is only the part the user has highlighted.
/// Never populated for a password field. Sanitized, and dropped entirely for a sensitive field, by
/// the engine.
/// </param>
public sealed record UiaTarget(
    string? Role,
    string? Name,
    string? HelpText,
    string? Value,
    string? AutomationId,
    bool IsPassword,
    BoundingBox? Bounds,
    uint ProcessId,
    IntPtr WindowHandle,
    string? RawDocumentUrl = null,
    string? SelectedText = null);

/// <summary>The outcome of a resolution request.</summary>
/// <param name="Status">Which branch produced this result.</param>
/// <param name="Target">The resolved target when <see cref="UiaStatus.Resolved"/>.</param>
public sealed record UiaResolution(UiaStatus Status, UiaTarget? Target = null);

/// <summary>
/// Resolves click targets on a single dedicated STA worker thread, as ANNEX-HOST section 7 requires:
/// all UI Automation lives here, the thread is COM-apartment initialized once, and one
/// <c>ElementFromPointBuildCache</c> plus a shared cache request fetches every property in one round
/// trip.
/// </summary>
/// <remarks>
/// <para>
/// The fallback ladder is the cheap-first one from ANNEX-HOST section 3: a <c>WindowFromPoint</c> hit
/// test finds the topmost foreign window and rejects invisible, transparent and tool windows and —
/// the second own-window exclusion layer — anything owned by this process, before any UIA call is
/// made. Only then is the element resolved and its properties read from the cache.
/// </para>
/// <para>
/// Each request is bounded by the caller-supplied timeout: the work is posted to the STA thread and
/// awaited, and a request that does not complete in time returns <see cref="UiaStatus.NoTarget"/>
/// rather than blocking the pipeline. This is how the MVP approximates the <c>IUIAutomation2</c>
/// connection and transaction timeouts, which are not wired in the hand-written interop.
/// </para>
/// <para>
/// A resolved target also carries the page URL when the window plausibly hosts one — the Windows
/// counterpart of the macOS <c>kAXDocument</c> read in ANNEX-HOST section 7. It is fetched by a
/// second, separately bounded request rather than inside the one that resolved the target, so that
/// an enrichment which overruns cannot cost the evidence it was only decorating. See
/// <see cref="WithDocumentUrl"/>.
/// </para>
/// </remarks>
public sealed class UiaResolver : IPasswordFieldLocator, IDisposable
{
    private static readonly int[] CachedProperties =
    {
        UiaConstants.UIA_ControlTypePropertyId,
        UiaConstants.UIA_NamePropertyId,
        UiaConstants.UIA_HelpTextPropertyId,
        UiaConstants.UIA_ValueValuePropertyId,
        UiaConstants.UIA_BoundingRectanglePropertyId,
        UiaConstants.UIA_AutomationIdPropertyId,
        UiaConstants.UIA_IsPasswordPropertyId,
        UiaConstants.UIA_ProcessIdPropertyId,
    };

    /// <summary>
    /// Share of the per-request budget one document-URL lookup may consume before its window is
    /// paused by the quarantine. The lookup is an extra on top of the click resolution and the two
    /// together still have to fit the caller's budget, so anything past half of it is already
    /// crowding out the target read the event cannot do without.
    /// </summary>
    private const double DocumentUrlBudgetShare = 0.5;

    /// <summary>The two properties the document lookup needs; a deliberately smaller payload.</summary>
    private static readonly int[] DocumentProperties =
    {
        UiaConstants.UIA_ControlTypePropertyId,
        UiaConstants.UIA_ValueValuePropertyId,
    };

    /// <summary>
    /// Share of the per-request budget one selection read may consume, on the same terms as
    /// <see cref="DocumentUrlBudgetShare"/>. Each enrichment is measured against what is actually
    /// left when it starts, so the two together can never exceed the caller's budget.
    /// </summary>
    private const double SelectedTextBudgetShare = 0.5;

    /// <summary>
    /// The one property the selection read needs on the re-acquired element: whether it is a
    /// password field. Nothing else is fetched, because nothing else is decided here.
    /// </summary>
    private static readonly int[] SelectionProperties =
    {
        UiaConstants.UIA_IsPasswordPropertyId,
    };

    /// <summary>
    /// Longest selection read across the process boundary, before <c>Redaction.Sanitize</c> bounds
    /// it to 200 characters for the archive. The same order of magnitude as the clipboard cap, and
    /// for the same reason: a user can select an entire document, and marshalling it would cost the
    /// click far more than the field is worth.
    /// </summary>
    private const int MaxSelectedTextChars = 4000;

    private readonly AppIdentityResolver _identity;
    private readonly TimeSpan _timeout;
    private readonly TimeSpan _documentUrlBudget;
    private readonly TimeSpan _selectedTextBudget;
    private readonly BlockingCollection<WorkItem> _work = new();
    private readonly ManualResetEventSlim _ready = new(false);

    /// <summary>
    /// Pauses the page-URL read per top-level window — the GA_ROOT handle and the process that owns
    /// it — after an overrun or a failure, for a backoff that expires. Used from both the STA worker
    /// and the calling threads; the quarantine is internally synchronized.
    /// </summary>
    private readonly LookupQuarantine<(uint ProcessId, IntPtr Window)> _documentQuarantine;

    /// <summary>The same for the selection read, per process, with its own history.</summary>
    private readonly LookupQuarantine<uint> _selectionQuarantine;

    private Thread? _thread;
    private IUIAutomation? _automation;
    private IUIAutomationCacheRequest? _cacheRequest;
    private IUIAutomationCacheRequest? _documentCacheRequest;
    private IUIAutomationCacheRequest? _selectionCacheRequest;
    private IUIAutomationCacheRequest? _passwordCacheRequest;
    private object? _documentCondition;
    private object? _passwordCondition;
    private volatile bool _running;

    /// <summary>Reports the last failure so the pipeline can flip the accessibility capability.</summary>
    public event Action<string>? SourceFailed;

    /// <summary>Creates the resolver.</summary>
    /// <param name="identity">Owner resolver, reused for the own-window exclusion.</param>
    /// <param name="timeout">
    /// Per-request budget; a request over budget yields no target. The document-URL lookup's own
    /// budget is derived from it rather than configured separately, because the lookup happens inside
    /// one such request and can only ever be a share of it.
    /// </param>
    /// <param name="lookupQuarantine">
    /// Backoff, capacity and retention for the two enrichment quarantines; from
    /// <see cref="Settings.UiaLookupQuarantine"/>.
    /// </param>
    public UiaResolver(
        AppIdentityResolver identity,
        TimeSpan timeout,
        LookupQuarantineOptions lookupQuarantine)
    {
        _identity = identity ?? throw new ArgumentNullException(nameof(identity));
        ArgumentNullException.ThrowIfNull(lookupQuarantine);
        _timeout = timeout;
        _documentUrlBudget = timeout * DocumentUrlBudgetShare;
        _selectedTextBudget = timeout * SelectedTextBudgetShare;
        _documentQuarantine = new(lookupQuarantine, TimeProvider.System);
        _selectionQuarantine = new(lookupQuarantine, TimeProvider.System);
    }

    /// <summary>Whether the automation client came up on the worker thread.</summary>
    public bool IsReady => _automation is not null;

    /// <summary>Starts the STA worker and waits until it has initialized (or failed to).</summary>
    public void Start()
    {
        if (_thread is not null)
        {
            return;
        }

        _running = true;
        _thread = new Thread(Run)
        {
            IsBackground = true,
            Name = "JazzUiaWorker",
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _ready.Wait();
    }

    /// <summary>
    /// Resolves the element under a screen point, and decorates it with its selection and page URL.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Each is a separate request on purpose. The target — role, name, bounds, owning process — is
    /// the event's primary evidence and is read first, under the full budget. The rest is
    /// enrichment, and each piece is asked for afterwards under whatever is left, so a provider that
    /// answers slowly loses only the decoration. Folding them into one request meant the click
    /// itself degraded to a bare pointer rect whenever an enrichment overran, which is the wrong
    /// trade: the facts already in hand were being thrown away for fields the event never needed.
    /// </para>
    /// <para>
    /// The selection is asked for before the URL because it is the stronger evidence of the two —
    /// what the user had highlighted when they clicked, rather than which page they were on — and
    /// because the two gates almost never both open for the same click. Since each enrichment is
    /// bounded by what is genuinely left at the moment it starts, the whole call stays inside the
    /// caller's per-request budget however the two divide it.
    /// </para>
    /// </remarks>
    /// <param name="x">Screen x coordinate.</param>
    /// <param name="y">Screen y coordinate.</param>
    /// <param name="withSelection">
    /// Whether to read the text selection. False for the events that do not carry one — a scroll
    /// records where the user was, not what they had highlighted — because an enrichment whose
    /// result is discarded is pure cost against the same budget the click has to fit inside.
    /// </param>
    public UiaResolution ResolveAt(int x, int y, bool withSelection = true)
    {
        long startedAt = Stopwatch.GetTimestamp();
        UiaResolution? resolution = Dispatch(() => ResolveAtCore(x, y), _timeout);
        if (resolution is null)
        {
            return new UiaResolution(UiaStatus.NoTarget);
        }

        if (resolution is not { Status: UiaStatus.Resolved, Target: { } target })
        {
            return resolution;
        }

        UiaTarget enriched = withSelection
            ? WithSelectedText(target, Remaining(startedAt), FromPoint(x, y))
            : target;
        return resolution with { Target = WithDocumentUrl(enriched, Remaining(startedAt)) };
    }

    /// <summary>
    /// Resolves the currently focused element, and its selection (for clipboard and typing targets).
    /// </summary>
    /// <param name="withSelection">
    /// Whether to read the text selection. True only for clipboard events, which are the ones that
    /// carry it: a <c>copy</c> or <c>cut</c> records the selection and deliberately not the
    /// clipboard, which is still holding the previous transfer at key-down, so this is the only
    /// place the evidence for those events comes from. The typing path asks for the focused element
    /// several times per run purely to reconcile the field's value, and must not pay for a field its
    /// event does not have. No page URL either way: the taxonomy puts none on a clipboard event.
    /// </param>
    public UiaTarget? ResolveFocused(bool withSelection = false)
    {
        long startedAt = Stopwatch.GetTimestamp();
        if (Dispatch(ResolveFocusedCore, _timeout)?.Target is not { } target)
        {
            return null;
        }

        return withSelection ? WithSelectedText(target, Remaining(startedAt), FromFocus) : target;
    }

    /// <summary>
    /// Finds password fields in <paramref name="windowId"/> on the STA worker.
    /// </summary>
    /// <remarks>
    /// A timeout, a missing automation client, or a password field whose rectangle cannot be read
    /// all return <see cref="PasswordFieldLookup.Failed"/>. The screenshot path then drops the
    /// frame rather than encoding pixels that may still show the secret.
    /// </remarks>
    public PasswordFieldLookup Find(long windowId)
    {
        PasswordFieldLookup? lookup = Dispatch(() => FindPasswordFieldsCore(windowId), _timeout);
        return lookup ?? new PasswordFieldLookup.Failed();
    }

    /// <summary>What is left of one per-request budget, possibly negative.</summary>
    private TimeSpan Remaining(long startedAt) => _timeout - Stopwatch.GetElapsedTime(startedAt);

    /// <summary>Stops the worker and releases the automation client.</summary>
    public void Stop()
    {
        if (!_running)
        {
            return;
        }

        _running = false;
        _work.CompleteAdding();
        _thread?.Join(TimeSpan.FromSeconds(2));
        _thread = null;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Stop();
        _work.Dispose();
        _ready.Dispose();
    }

    /// <summary>
    /// Posts one unit of work to the STA thread and waits <paramref name="timeout"/> for it, or
    /// returns <see langword="null"/> when the worker is gone or the wait expires. An expired wait
    /// abandons the item rather than cancelling it — UI Automation offers no cancellation, so the
    /// call runs to completion on the worker — which is exactly why the caller must be able to
    /// return something useful without it.
    /// </summary>
    private T? Dispatch<T>(Func<T> work, TimeSpan timeout) where T : class
    {
        if (!_running || _work.IsAddingCompleted)
        {
            return null;
        }

        var item = new WorkItem(() => work());
        try
        {
            _work.Add(item);
        }
        catch (InvalidOperationException)
        {
            return null;
        }

        return item.Completion.Wait(timeout) ? item.Result as T : null;
    }

    private void Run()
    {
        NativeMethods.CoInitializeEx(IntPtr.Zero, NativeMethods.COINIT_APARTMENTTHREADED);
        try
        {
            Initialize();
        }
        catch (Exception ex)
        {
            SourceFailed?.Invoke(ex.Message);
        }
        finally
        {
            _ready.Set();
        }

        try
        {
            foreach (WorkItem item in _work.GetConsumingEnumerable())
            {
                try
                {
                    item.Result = item.Work();
                }
                catch (Exception ex)
                {
                    item.Result = null;
                    SourceFailed?.Invoke(ex.Message);
                }
                finally
                {
                    item.Completion.Set();
                }
            }
        }
        catch (InvalidOperationException)
        {
            // CompleteAdding raced with the consumer; treat as a clean shutdown.
        }

        NativeMethods.CoUninitialize();
    }

    private void Initialize()
    {
        Type type = Type.GetTypeFromCLSID(UiaConstants.CLSID_CUIAutomation8)
            ?? throw new InvalidOperationException("CUIAutomation8 CLSID is not registered.");
        _automation = (IUIAutomation)(Activator.CreateInstance(type)
            ?? throw new InvalidOperationException("Failed to create the UI Automation client."));

        if (_automation.CreateCacheRequest(out IUIAutomationCacheRequest? request) < 0 || request is null)
        {
            throw new InvalidOperationException("Failed to create a UI Automation cache request.");
        }

        foreach (int propertyId in CachedProperties)
        {
            request.AddProperty(propertyId);
        }

        _cacheRequest = request;

        // The document lookup is best-effort: if either of its two objects cannot be created the
        // click path is unaffected and only the URL is missing, so this does not throw.
        if (_automation.CreateCacheRequest(out IUIAutomationCacheRequest? documentRequest) >= 0
            && documentRequest is not null)
        {
            foreach (int propertyId in DocumentProperties)
            {
                documentRequest.AddProperty(propertyId);
            }

            _documentCacheRequest = documentRequest;
        }

        if (_automation.CreatePropertyCondition(
                UiaConstants.UIA_ControlTypePropertyId,
                UiaConstants.UIA_DocumentControlTypeId,
                out object? condition) >= 0)
        {
            _documentCondition = condition;
        }

        // Also best-effort, and for the same reason: without it the click keeps every field it had
        // and only the selection is missing.
        if (_automation.CreateCacheRequest(out IUIAutomationCacheRequest? selectionRequest) >= 0
            && selectionRequest is not null)
        {
            foreach (int propertyId in SelectionProperties)
            {
                selectionRequest.AddProperty(propertyId);
            }

            _selectionCacheRequest = selectionRequest;
        }

        // Password-field lookup is on the screenshot path. If the condition cannot be created,
        // Find returns Failed and the frame is dropped.
        if (_automation.CreateCacheRequest(out IUIAutomationCacheRequest? passwordRequest) >= 0
            && passwordRequest is not null)
        {
            passwordRequest.AddProperty(UiaConstants.UIA_IsPasswordPropertyId);
            passwordRequest.AddProperty(UiaConstants.UIA_BoundingRectanglePropertyId);
            _passwordCacheRequest = passwordRequest;
        }

        if (_automation.CreatePropertyCondition(
                UiaConstants.UIA_IsPasswordPropertyId,
                true,
                out object? passwordCondition) >= 0)
        {
            _passwordCondition = passwordCondition;
        }
    }

    private UiaResolution ResolveAtCore(int x, int y)
    {
        if (_automation is null || _cacheRequest is null)
        {
            return new UiaResolution(UiaStatus.NoTarget);
        }

        var point = new NativeMethods.POINT { X = x, Y = y };
        IntPtr root = TopmostForeignWindow(point);
        if (root == OwnWindowSentinel)
        {
            return new UiaResolution(UiaStatus.OwnWindow);
        }

        int hr = _automation.ElementFromPointBuildCache(
            new UiaPoint { X = x, Y = y },
            _cacheRequest,
            out IUIAutomationElement? element);
        if (hr < 0 || element is null)
        {
            return new UiaResolution(UiaStatus.NoTarget);
        }

        try
        {
            UiaTarget target = ReadTarget(element, root);

            // Third exclusion layer: reject an element whose resolved owner is our own process.
            if (target.ProcessId == (uint)Environment.ProcessId)
            {
                return new UiaResolution(UiaStatus.OwnWindow);
            }

            // The page URL is deliberately not read here. This work item carries the evidence the
            // event cannot do without, and it ends the moment that evidence is in hand.
            return new UiaResolution(UiaStatus.Resolved, target);
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.ReleaseComObject(element);
        }
    }

    /// <summary>
    /// Attempts to decorate an already-resolved target with its page URL, and gives up quietly.
    /// </summary>
    /// <param name="target">The target as resolved; returned unchanged when the lookup is skipped.</param>
    /// <param name="remaining">
    /// What is left of the caller's budget after the target was resolved. The lookup gets the smaller
    /// of this and <see cref="_documentUrlBudget"/>, which keeps the whole of
    /// <see cref="ResolveAt"/> inside the same per-request budget it always had while still letting
    /// the target survive an enrichment that runs past it.
    /// </param>
    private UiaTarget WithDocumentUrl(UiaTarget target, TimeSpan remaining)
    {
        TimeSpan budget = remaining < _documentUrlBudget ? remaining : _documentUrlBudget;
        if (budget <= TimeSpan.Zero || !ShouldReadDocumentUrl(target))
        {
            return target;
        }

        IntPtr window = target.WindowHandle;

        // Keyed by the root window and the process that owns it, not by the element's process: a
        // browser owns every one of its windows, so a per-process key let one slow page blank the
        // address of every other window of that browser. The owner is read from the same GA_ROOT
        // window the lookup binds to, rather than trusted from the element.
        _ = NativeMethods.GetWindowThreadProcessId(window, out uint owner);
        LookupAttempt<(uint, IntPtr)>? attempt = _documentQuarantine.TryBegin((owner, window), budget);
        if (attempt is null)
        {
            return target;
        }

        UiaResolution? enriched = Dispatch(
            () => new UiaResolution(
                UiaStatus.Resolved,
                target with { RawDocumentUrl = RunLookup(attempt, () => ReadDocumentUrl(window)) }),
            budget);
        if (enriched is { Target: { } decorated })
        {
            return decorated;
        }

        // The wait expired with the provider still thinking, or the work never reached it. A lookup
        // still inside the provider is recorded as this attempt's failure now rather than when the
        // abandoned item finally returns, so later clicks stop queueing behind it; one that never
        // started is dropped by the worker unasked and costs the window nothing.
        attempt.Abandon();
        return target;
    }

    /// <summary>
    /// Attempts to decorate an already-resolved target with its text selection, and gives up quietly.
    /// </summary>
    /// <param name="target">The target as resolved; returned unchanged when the read is skipped.</param>
    /// <param name="remaining">What is left of the caller's budget.</param>
    /// <param name="acquire">
    /// Re-acquires the element on the worker thread. The element resolved for the target has already
    /// been released by then — holding a COM reference across two work items would leak it whenever
    /// the second one is abandoned at its deadline — so the selection read binds its own, exactly as
    /// the document lookup re-binds the window.
    /// </param>
    private UiaTarget WithSelectedText(UiaTarget target, TimeSpan remaining, ElementAcquirer acquire)
    {
        TimeSpan budget = remaining < _selectedTextBudget ? remaining : _selectedTextBudget;
        if (budget <= TimeSpan.Zero || !ShouldReadSelectedText(target))
        {
            return target;
        }

        // Keyed by process alone, because a focused element has no window handle to narrow it, and
        // kept apart from the page-URL history: a provider slow to answer one question is not
        // thereby slow to answer the other.
        LookupAttempt<uint>? attempt = _selectionQuarantine.TryBegin(target.ProcessId, budget);
        if (attempt is null)
        {
            return target;
        }

        UiaResolution? enriched = Dispatch(
            () => new UiaResolution(
                UiaStatus.Resolved,
                target with { SelectedText = RunLookup(attempt, () => ReadSelectedText(acquire)) }),
            budget);
        if (enriched is { Target: { } decorated })
        {
            return decorated;
        }

        // Same reasoning as the document lookup.
        attempt.Abandon();
        return target;
    }

    /// <summary>
    /// Runs one quarantined enrichment on the worker thread and reports its single terminal outcome.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The attempt is claimed before the provider is asked anything, so a lookup whose caller has
    /// already given up — or whose deadline passed while it sat in the queue — is dropped without a
    /// single UI Automation call and does not hold the one STA worker for an answer nobody is
    /// waiting for. Only these two enrichments carry the guard; the work item itself is the same
    /// abandon-not-cancel item every request uses.
    /// </para>
    /// <para>
    /// This bounds what the client chooses to start, not what a provider does once called. The
    /// native <c>IUIAutomation2</c> connection and transaction timeouts are still not wired (see the
    /// class remarks), so a provider that hangs inside one call holds the worker until it returns;
    /// that is out of scope for the quarantine.
    /// </para>
    /// </remarks>
    private static string? RunLookup<TKey>(
        LookupAttempt<TKey> attempt,
        Func<(string? Value, LookupOutcome Outcome)> lookup)
        where TKey : notnull
    {
        if (!attempt.TryStart())
        {
            return null;
        }

        LookupOutcome outcome = LookupOutcome.Failed;
        try
        {
            (string? value, outcome) = lookup();
            return value;
        }
        catch (Exception ex) when (ex is InvalidCastException or System.Runtime.InteropServices.COMException)
        {
            // The URL and the selection are context, not the event. A provider that answers badly
            // costs that one field — the click, its target and its owner are already resolved — so
            // this stays quiet rather than flipping the accessibility capability on the session.
            return null;
        }
        finally
        {
            // Any other exception still reaches the worker loop, which reports it as before; it is
            // this attempt's failure all the same, so the attempt is never left in flight.
            attempt.Complete(outcome);
        }
    }

    /// <summary>
    /// The cheap gate on the selection read, run on the calling thread: a control type that cannot
    /// hold text costs nothing but a comparison, and a paused process is refused by the quarantine
    /// before any work is posted.
    /// </summary>
    /// <remarks>
    /// A password field is refused outright. The engine drops <c>selectedText</c> for a sensitive
    /// field anyway, but the cheapest way not to leak a password is never to read it out of the
    /// provider in the first place — the value that is never fetched cannot be mishandled later.
    /// </remarks>
    private bool ShouldReadSelectedText(UiaTarget target) =>
        !target.IsPassword
        && _selectionCacheRequest is not null
        && UiaConstants.MayCarryTextSelection(target.Role);

    /// <summary>
    /// Reads the element's current text selection, which is the Windows counterpart of the macOS
    /// <c>kAXSelectedText</c> read (ANNEX-HOST sections 3 and 7).
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is what makes a recorded copy, cut or click mean something. "The user pressed Ctrl+C in
    /// Excel" is barely evidence; "the user copied this cell reference" is. The clipboard is
    /// deliberately never read for a copy — at key-down it still holds the previous transfer — so
    /// the selection is the only honest source there is.
    /// </para>
    /// <para>
    /// Bounded exactly as the document URL is, and for the same reason: an enrichment must never
    /// cost the click. It runs in its own work item under its own share of the budget, the role gate
    /// rejects most elements before any work is posted, the text that crosses the boundary is capped,
    /// and a provider that overruns or fails is paused by the selection quarantine with a backoff
    /// that grows while it keeps failing and clears the first time it answers in time.
    /// </para>
    /// <para>
    /// Every failed HRESULT is reported as <see cref="LookupOutcome.Failed"/> rather than folded into
    /// "no selection", because only the outcome tells the quarantine a sick provider from an element
    /// that simply has nothing highlighted.
    /// </para>
    /// </remarks>
    private (string? Text, LookupOutcome Outcome) ReadSelectedText(ElementAcquirer acquire)
    {
        if (_automation is null || _selectionCacheRequest is null)
        {
            return (null, LookupOutcome.Skipped);
        }

        if (acquire(out IUIAutomationElement? element) < 0)
        {
            return (null, LookupOutcome.Failed);
        }

        if (element is null)
        {
            return (null, LookupOutcome.Absent);
        }

        try
        {
            // The element under the point may have changed between the two work items. Re-check
            // rather than trust the first read: the direction that matters is never reading a
            // selection out of something that has since become a password field. A read that fails
            // outright is therefore not taken as "not a password" either.
            if (element.GetCachedPropertyValue(UiaConstants.UIA_IsPasswordPropertyId, out object? isPassword) < 0)
            {
                return (null, LookupOutcome.Failed);
            }

            return isPassword is true ? (null, LookupOutcome.Absent) : ReadSelectionFrom(element);
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.ReleaseComObject(element);
        }
    }

    /// <summary>
    /// The pattern walk itself: element to <c>TextPattern</c> to the selection's first range to its
    /// text.
    /// </summary>
    /// <remarks>
    /// Only the first range is read. A multi-range selection is a column selection in a grid or a
    /// discontiguous selection in a document; concatenating those would fabricate a string the user
    /// never had in one piece, and the archive's job is to record what happened rather than to
    /// improve on it.
    /// </remarks>
    private static (string? Text, LookupOutcome Outcome) ReadSelectionFrom(IUIAutomationElement element)
    {
        if (element.GetCurrentPattern(UiaConstants.UIA_TextPatternId, out object? pattern) < 0)
        {
            return (null, LookupOutcome.Failed);
        }

        // S_OK with a null object is how a provider says it does not support the pattern, which is
        // the ordinary answer for most of the elements that get this far.
        if (pattern is not IUIAutomationTextPattern text)
        {
            return (null, LookupOutcome.Absent);
        }

        try
        {
            if (text.GetSelection(out IUIAutomationTextRangeArray? ranges) < 0)
            {
                return (null, LookupOutcome.Failed);
            }

            if (ranges is null)
            {
                return (null, LookupOutcome.Absent);
            }

            try
            {
                if (ranges.get_Length(out int length) < 0)
                {
                    return (null, LookupOutcome.Failed);
                }

                if (length <= 0)
                {
                    return (null, LookupOutcome.Absent);
                }

                if (ranges.GetElement(0, out IUIAutomationTextRange? range) < 0)
                {
                    return (null, LookupOutcome.Failed);
                }

                if (range is null)
                {
                    return (null, LookupOutcome.Absent);
                }

                try
                {
                    if (range.GetText(MaxSelectedTextChars, out string? selection) < 0)
                    {
                        return (null, LookupOutcome.Failed);
                    }

                    return string.IsNullOrEmpty(selection)
                        ? (selection, LookupOutcome.Absent)
                        : (selection, LookupOutcome.Found);
                }
                finally
                {
                    System.Runtime.InteropServices.Marshal.ReleaseComObject(range);
                }
            }
            finally
            {
                System.Runtime.InteropServices.Marshal.ReleaseComObject(ranges);
            }
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.ReleaseComObject(text);
        }
    }

    /// <summary>
    /// Binds an element on the worker thread and returns the provider's HRESULT, so that a failed
    /// bind can be told apart from a point or focus that legitimately has no element.
    /// </summary>
    private delegate int ElementAcquirer(out IUIAutomationElement? element);

    /// <summary>
    /// Re-acquires the element under a screen point, on the worker thread. Only called by
    /// <see cref="ReadSelectedText"/> after it has checked that both automation objects exist.
    /// </summary>
    private ElementAcquirer FromPoint(int x, int y) =>
        (out IUIAutomationElement? element) => _automation!.ElementFromPointBuildCache(
            new UiaPoint { X = x, Y = y },
            _selectionCacheRequest!,
            out element);

    /// <summary>Re-acquires the focused element, on the worker thread; same precondition.</summary>
    private int FromFocus(out IUIAutomationElement? element) =>
        _automation!.GetFocusedElementBuildCache(_selectionCacheRequest!, out element);

    /// <summary>
    /// The cheap gate, run on the calling thread so that a click which was never going to yield a URL
    /// costs no second round trip to the worker at all: a non-browser window class is an in-process
    /// Win32 call. A paused window is refused afterwards by the quarantine, also before any work is
    /// posted.
    /// </summary>
    private bool ShouldReadDocumentUrl(UiaTarget target) =>
        target.WindowHandle != IntPtr.Zero
        && _documentCacheRequest is not null
        && _documentCondition is not null
        && UiaConstants.IsWebDocumentHostClass(WindowClassName(target.WindowHandle));

    /// <summary>
    /// Reads the page URL of the window the click landed in, for the windows that plausibly host one.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Most knowledge work happens in a browser, and an event that records "Microsoft Edge" without
    /// recording which page is much weaker evidence than one that records both. The URL is the
    /// <c>Value</c> of the window's <c>Document</c> element, which is what Chromium and Gecko publish
    /// their address as — the same place a screen reader reads it from.
    /// </para>
    /// <para>
    /// The address bar is deliberately not consulted as a fallback. Its value is whatever the user has
    /// typed, so it is half-finished input rather than a location, and it is exactly the field a
    /// mistyped password lands in.
    /// </para>
    /// <para>
    /// Four things keep this from costing the click. It runs in its own work item, bounded by its own
    /// share of the budget, so an overrun loses the URL and not the target — see
    /// <see cref="WithDocumentUrl"/>. The window class gate rejects every non-browser window for the
    /// price of an in-process Win32 call, before any work is posted. The lookup itself is two
    /// cross-process calls, not a client-side tree walk: one to bind the window and one
    /// <c>FindFirstBuildCache</c> whose control-type condition the provider evaluates on its own side
    /// and answers with the first match in depth-first order — and in a browser that first
    /// <c>Document</c> is the ancestor of the page content, so the search stops above the page rather
    /// than descending through it. Finally, a window whose lookup overruns or fails is paused by the
    /// document quarantine, with a backoff that grows while it keeps failing,
    /// so a pathological page costs one slow click per pause, and its sibling windows nothing.
    /// </para>
    /// </remarks>
    private (string? Url, LookupOutcome Outcome) ReadDocumentUrl(IntPtr window)
    {
        // The caller has already applied the class gate; it is repeated because the work item may
        // sit in the queue long enough for the window to close or be reused.
        if (window == IntPtr.Zero
            || _automation is null
            || _documentCacheRequest is null
            || _documentCondition is null
            || !UiaConstants.IsWebDocumentHostClass(WindowClassName(window)))
        {
            return (null, LookupOutcome.Skipped);
        }

        return FindDocumentUrl(window);
    }

    /// <summary>
    /// The two-call lookup itself; see <see cref="ReadDocumentUrl"/> for why it is bounded. Every
    /// failed HRESULT, including the <c>PreserveSig</c> property read that <see cref="ReadString"/>
    /// would hide, is reported as a failure rather than as "no URL".
    /// </summary>
    private (string? Url, LookupOutcome Outcome) FindDocumentUrl(IntPtr window)
    {
        if (_automation!.ElementFromHandleBuildCache(
                window,
                _documentCacheRequest!,
                out IUIAutomationElement? root) < 0
            || root is null)
        {
            return (null, LookupOutcome.Failed);
        }

        try
        {
            if (root.FindFirstBuildCache(
                    UiaConstants.TreeScope_Descendants,
                    _documentCondition!,
                    _documentCacheRequest!,
                    out IUIAutomationElement? document) < 0)
            {
                return (null, LookupOutcome.Failed);
            }

            // FindFirst answers S_OK with no element when the window hosts no document at all,
            // which is the ordinary case for an Electron application or a browser settings page.
            if (document is null)
            {
                return (null, LookupOutcome.Absent);
            }

            try
            {
                if (document.GetCachedPropertyValue(UiaConstants.UIA_ValueValuePropertyId, out object? value) < 0)
                {
                    return (null, LookupOutcome.Failed);
                }

                string? url = value as string;
                return string.IsNullOrEmpty(url) ? (url, LookupOutcome.Absent) : (url, LookupOutcome.Found);
            }
            finally
            {
                System.Runtime.InteropServices.Marshal.ReleaseComObject(document);
            }
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.ReleaseComObject(root);
        }
    }

    private static string? WindowClassName(IntPtr window)
    {
        var buffer = new StringBuilder(NativeMethods.MaxWindowClassNameLength);
        int copied = NativeMethods.GetClassNameW(window, buffer, buffer.Capacity);
        return copied > 0 ? buffer.ToString() : null;
    }

    private UiaResolution ResolveFocusedCore()
    {
        if (_automation is null || _cacheRequest is null)
        {
            return new UiaResolution(UiaStatus.NoTarget);
        }

        if (_automation.GetFocusedElementBuildCache(_cacheRequest, out IUIAutomationElement? element) < 0
            || element is null)
        {
            return new UiaResolution(UiaStatus.NoTarget);
        }

        try
        {
            UiaTarget target = ReadTarget(element, IntPtr.Zero);
            return target.ProcessId == (uint)Environment.ProcessId
                ? new UiaResolution(UiaStatus.OwnWindow)
                : new UiaResolution(UiaStatus.Resolved, target);
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.ReleaseComObject(element);
        }
    }

    private static readonly IntPtr OwnWindowSentinel = new(-1);

    private IntPtr TopmostForeignWindow(NativeMethods.POINT point)
    {
        IntPtr window = NativeMethods.WindowFromPoint(point);
        if (window == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        IntPtr root = NativeMethods.GetAncestor(window, NativeMethods.GA_ROOT);
        if (root == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        if (_identity.IsOwnWindow(root))
        {
            return OwnWindowSentinel;
        }

        if (!NativeMethods.IsWindowVisible(root))
        {
            return IntPtr.Zero;
        }

        long exStyle = NativeMethods.GetWindowLongPtrW(root, NativeMethods.GWL_EXSTYLE).ToInt64();
        if ((exStyle & NativeMethods.WS_EX_TRANSPARENT) != 0 || (exStyle & NativeMethods.WS_EX_TOOLWINDOW) != 0)
        {
            return IntPtr.Zero;
        }

        return root;
    }

    private static UiaTarget ReadTarget(IUIAutomationElement element, IntPtr window)
    {
        string? role = UiaConstants.ControlTypeName(ReadInt(element, UiaConstants.UIA_ControlTypePropertyId) ?? 0);
        string? name = ReadString(element, UiaConstants.UIA_NamePropertyId);
        string? helpText = ReadString(element, UiaConstants.UIA_HelpTextPropertyId);
        string? value = ReadString(element, UiaConstants.UIA_ValueValuePropertyId);
        string? automationId = ReadString(element, UiaConstants.UIA_AutomationIdPropertyId);
        bool isPassword = ReadBool(element, UiaConstants.UIA_IsPasswordPropertyId);
        BoundingBox? bounds = ReadRectangle(element);
        uint processId = (uint)(ReadInt(element, UiaConstants.UIA_ProcessIdPropertyId) ?? 0);

        return new UiaTarget(role, name, helpText, value, automationId, isPassword, bounds, processId, window);
    }

    private static string? ReadString(IUIAutomationElement element, int propertyId) =>
        element.GetCachedPropertyValue(propertyId, out object? value) >= 0 && value is string text
            ? text
            : null;

    private static int? ReadInt(IUIAutomationElement element, int propertyId) =>
        element.GetCachedPropertyValue(propertyId, out object? value) >= 0 && value is int number
            ? number
            : null;

    private static bool ReadBool(IUIAutomationElement element, int propertyId) =>
        element.GetCachedPropertyValue(propertyId, out object? value) >= 0 && value is bool flag && flag;

    private static BoundingBox? ReadRectangle(IUIAutomationElement element)
    {
        if (element.GetCachedPropertyValue(UiaConstants.UIA_BoundingRectanglePropertyId, out object? value) < 0)
        {
            return null;
        }

        // The bounding rectangle marshals from a SAFEARRAY of four R8 as double[]: left, top, w, h.
        if (value is double[] { Length: 4 } rect)
        {
            return new BoundingBox(rect[0], rect[1], rect[2], rect[3]);
        }

        return null;
    }

    /// <summary>
    /// Walks the captured window for <c>IsPassword</c> elements and reads each bounding rectangle.
    /// </summary>
    private PasswordFieldLookup FindPasswordFieldsCore(long windowId)
    {
        if (_automation is null || _passwordCacheRequest is null || _passwordCondition is null)
        {
            return new PasswordFieldLookup.Failed();
        }

        var hwnd = (IntPtr)windowId;
        if (hwnd == IntPtr.Zero)
        {
            return new PasswordFieldLookup.Failed();
        }

        if (_automation.ElementFromHandleBuildCache(
                hwnd,
                _passwordCacheRequest,
                out IUIAutomationElement? root) < 0
            || root is null)
        {
            return new PasswordFieldLookup.Failed();
        }

        try
        {
            if (root.FindAllBuildCache(
                    UiaConstants.TreeScope_Subtree,
                    _passwordCondition,
                    _passwordCacheRequest,
                    out IUIAutomationElementArray? found) < 0
                || found is null)
            {
                return new PasswordFieldLookup.Failed();
            }

            try
            {
                if (found.get_Length(out int length) < 0 || length < 0)
                {
                    return new PasswordFieldLookup.Failed();
                }

                var fields = new List<BoundingBox?>(length);
                for (int i = 0; i < length; i++)
                {
                    if (found.GetElement(i, out IUIAutomationElement? element) < 0 || element is null)
                    {
                        return new PasswordFieldLookup.Failed();
                    }

                    try
                    {
                        fields.Add(ReadRectangle(element));
                    }
                    finally
                    {
                        System.Runtime.InteropServices.Marshal.ReleaseComObject(element);
                    }
                }

                return new PasswordFieldLookup.Found(fields);
            }
            finally
            {
                System.Runtime.InteropServices.Marshal.ReleaseComObject(found);
            }
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.ReleaseComObject(root);
        }
    }

    private sealed class WorkItem
    {
        public WorkItem(Func<object?> work) => Work = work;

        public Func<object?> Work { get; }

        public ManualResetEventSlim Completion { get; } = new(false);

        public object? Result { get; set; }
    }
}
