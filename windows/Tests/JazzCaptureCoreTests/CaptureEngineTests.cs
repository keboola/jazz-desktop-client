using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using JazzCaptureCore;
using JazzCaptureCore.Archive;
using JazzCaptureCore.Audio;
using JazzCaptureCore.Delivery;
using JazzCaptureCore.Journal;
using JazzCaptureCore.Json;
using JazzCaptureCoreTests.Support;

namespace JazzCaptureCoreTests;

/// <summary>
/// Exercises the capture engine end to end: journal admission, event projection, redaction,
/// denylist gaps, and the review decision that turns a committed capture into a container.
/// </summary>
/// <remarks>
/// The outer gate is <c>contract/archive/validate_archives.py</c> run over the directory the engine
/// finalizes; everything else in here only pins behaviour the validator cannot see.
/// </remarks>
public sealed class CaptureEngineTests : IDisposable
{
    private const string Browser = "Contoso.Browser";
    private const string Editor = "Contoso.Editor";
    private const string SecretApp = "Contoso.Vault";
    private const string ArtifactKind = "attachment";
    private const string FixtureName = "91-windows-engine";

    /// <summary>How long the fixture screenshot took to acquire; also its timing error.</summary>
    private const long ScreenshotDurationMillis = 125;

    private static readonly byte[] Payload = { 0x6a, 0x61, 0x7a, 0x7a };

    [Fact]
    public void DeliveryObserverSeesDurableStartupAndLaterEventsExactlyOnce()
    {
        var seen = new List<JazzCaptureCore.ActivityEvent>();
        CaptureEngine engine = CaptureEngine.Start(Config() with { DeliveryObserver = (_, e) => seen.Add(e) });
        engine.Observe(Click(1));
        Assert.Equal("session_start", seen[0].EventType);
        Assert.Contains(seen, e => e.EventType == "click");
        Assert.Equal(seen.Count, seen.Select(e => e.EventId).Distinct().Count());
    }

    [Fact]
    public void DeliveryObserverFailureDoesNotStopCapture()
    {
        CaptureEngine engine = CaptureEngine.Start(Config() with { DeliveryObserver = (_, _) => throw new InvalidOperationException() });
        engine.Observe(Click(1));
        Assert.Equal(2, engine.EventCount);
    }

    /// <summary>
    /// Issue #48 acceptance: masking happens once, during projection, before either sink ever sees
    /// the event -- the observer <see cref="App.SendCapturedEventAsync"/> spools from is not a
    /// separately-sanitized copy that could drift from what the journal recorded. Modelled on
    /// <see cref="SensitiveTargetsDropTheirTextSelectionAndClipboard"/>, which already proves the
    /// journal side of this; this test is the plan's own §5 row ("the observer receives the same
    /// sanitized event the journal recorded"), placed here alongside the other <c>DeliveryObserver</c>
    /// tests rather than in <c>CaptureEngineDeliveryTests</c> (which, on this codebase, is actually
    /// about the confirmed-archive delivery queue, not the live OTLP projection).
    /// </summary>
    [Fact]
    public void TheObserverReceivesTheSameSanitizedEventTheJournalRecorded()
    {
        JazzCaptureCore.ActivityEvent? delivered = null;
        CaptureEngine engine = CaptureEngine.Start(Config() with
        {
            DeliveryObserver = (_, e) => { if (e.EventType == "paste") delivered = e; },
        });
        engine.Observe(new PasteEvent
        {
            OccurredAt = _clock.Next(),
            Application = new AppIdentity(AppIdentity.AumidNamespace, Editor),
            TargetRole = "Edit",
            TargetAccessibleName = "Password",
            TargetText = "hunter2",
            SelectedText = "hunter2",
            ClipboardText = "hunter2",
            IsSensitive = true,
        });
        engine.Stop();
        engine.ConfirmAndExport(QueueDir());

        Assert.NotNull(delivered);
        JsonObject payload = Assert.Single(ActivityPayloads(engine), p => (string?)p["eventType"] == "paste");

        // Masked at the ActivityEvent level, not merely omitted from the JSON payload -- the observer
        // never even holds the raw text.
        Assert.Null(delivered!.SelectedText);
        Assert.Null(delivered.ClipboardText);
        Assert.True(delivered.IsSensitive);
        Assert.False(payload.ContainsKey("selectedText"));
        Assert.False(payload.ContainsKey("clipboardText"));
        Assert.Equal(delivered.SessionId, (string?)payload["sessionId"]);
        Assert.Equal(delivered.EventId, (string?)payload["eventId"]);
        Assert.Equal((long?)delivered.Sequence, (long?)payload["sequence"]);
    }

    /// <summary>
    /// Issue #48 acceptance: the live OTLP projection and the archive record are two views of the
    /// same canonical identifiers, never independent capture truth (#48 plan §4, "Canonical ids
    /// shared with the archive"). Parses both the journal payload and the real
    /// <see cref="OtlpMapper.Attributes"/> projection of the exact event the observer received.
    /// </summary>
    [Fact]
    public void TheLiveProjectionAndTheArchiveRecordCarryTheSameSessionEventAndSequenceIds()
    {
        JazzCaptureCore.ActivityEvent? delivered = null;
        CaptureEngine engine = CaptureEngine.Start(Config() with
        {
            DeliveryObserver = (_, e) => { if (e.EventType == "click") delivered = e; },
        });
        engine.Observe(Click(1));
        engine.Stop();
        engine.ConfirmAndExport(QueueDir());

        Assert.NotNull(delivered);
        JsonObject payload = Assert.Single(ActivityPayloads(engine), p => (string?)p["eventType"] == "click");
        IReadOnlyList<OtlpKeyValue> attributes = OtlpMapper.Attributes(delivered!, DeliveryOtlpContext);

        Assert.Equal((string?)payload["sessionId"], StringAttribute(attributes, "sessionId"));
        Assert.Equal((string?)payload["eventId"], StringAttribute(attributes, "eventId"));
        Assert.Equal((long?)payload["sequence"], attributes.Single(a => a.Key == "sequence").Value.Integer);
    }

    /// <summary>
    /// The prepare-early seam (#73): a preparer that succeeds stamps the Keboola Files id on the
    /// event handed to the ordinary delivery observer, and that stamped id survives the real OTLP
    /// mapper — proving the design's central claim that there is no second delivery path for
    /// screenshot-bearing observations, only one event carrying one extra field.
    /// </summary>
    [Fact]
    public void ScreenshotDeliveryPrepareSuccessStampsScreenshotIdOnTheDeliveredEventAndMapsToOtlp()
    {
        var seen = new List<JazzCaptureCore.ActivityEvent>();
        CaptureEngine engine = CaptureEngine.Start(Config(screenshots: true) with
        {
            DeliveryObserver = (_, e) => seen.Add(e),
            ScreenshotDeliveryPreparer = _ => "12345",
        });

        ArtifactAttachment frame = Screenshot().Attach(ScreenshotBytes.TinyJpeg, engine.CapturePolicy);
        engine.ObserveWithArtifact(Click(1), frame, frame.Quality);

        JazzCaptureCore.ActivityEvent delivered = Assert.Single(seen, e => e.EventType == "click");
        Assert.Equal("12345", delivered.ScreenshotId);

        IReadOnlyList<OtlpKeyValue> attributes = OtlpMapper.Attributes(delivered, DeliveryOtlpContext);
        Assert.Equal("12345", StringAttribute(attributes, "screenshot_id"));
    }

    /// <summary>
    /// The archive is capture truth and must not depend on a live transport's identifiers: the
    /// journal record built before the preparer runs must never carry the Files id it produced.
    /// Correlation from an archive back to a Files object runs solely through the Files object's own
    /// tags (archive/capture/session/artifact), never through the canonical record.
    /// </summary>
    [Fact]
    public void ScreenshotDeliveryPrepareSuccessLeavesTheJournalRecordWithoutAScreenshotId()
    {
        CaptureEngine engine = CaptureEngine.Start(Config(screenshots: true) with
        {
            ScreenshotDeliveryPreparer = _ => "12345",
        });

        ArtifactAttachment frame = Screenshot().Attach(ScreenshotBytes.TinyJpeg, engine.CapturePolicy);
        engine.ObserveWithArtifact(Click(1), frame, frame.Quality);
        engine.Stop();
        engine.ConfirmAndExport(QueueDir());

        JsonObject payload = Assert.Single(
            ActivityPayloads(engine),
            p => (string?)p["eventType"] == "click");
        Assert.False(payload.ContainsKey("screenshotId"));
    }

    /// <summary>
    /// A preparer that fails its budget and returns null must emit an event indistinguishable from
    /// one captured with no preparer configured at all, apart from the (both-null) screenshot id:
    /// the accepted inconsistency has no other observable side effect.
    /// </summary>
    [Fact]
    public void ScreenshotDeliveryPrepareReturningNullEmitsTheSameEventAsHavingNoPreparerConfigured()
    {
        var fixedOccurredAt = new DateTimeOffset(2026, 7, 22, 9, 0, 0, TimeSpan.Zero);

        JazzCaptureCore.ActivityEvent Deliver(Func<ArtifactDeliveryDescriptor, string?>? preparer)
        {
            JazzCaptureCore.ActivityEvent? captured = null;
            CaptureEngine engine = CaptureEngine.Start(Config(screenshots: true) with
            {
                DeliveryObserver = (_, e) => { if (e.EventType == "click") { captured = e; } },
                ScreenshotDeliveryPreparer = preparer,
            });
            ArtifactAttachment frame = Screenshot().Attach(ScreenshotBytes.TinyJpeg, engine.CapturePolicy);
            engine.ObserveWithArtifact(
                new ClickEvent
                {
                    OccurredAt = fixedOccurredAt,
                    Application = new AppIdentity(AppIdentity.AumidNamespace, Editor, "Contoso Editor", "2.0"),
                    System = "Contoso Editor",
                    TargetRole = "Button",
                    TargetAccessibleName = "Save",
                    TargetBoundingBox = new BoundingBox(4, 8, 60, 20),
                    ClickCount = 1,
                },
                frame,
                frame.Quality);
            return captured ?? throw new InvalidOperationException("delivery observer never saw the click");
        }

        JazzCaptureCore.ActivityEvent nullReturning = Deliver(_ => null);
        JazzCaptureCore.ActivityEvent noPreparer = Deliver(null);

        Assert.Null(nullReturning.ScreenshotId);
        Assert.Null(noPreparer.ScreenshotId);

        // SessionId, EventId and GestureId are minted per capture (the last from a fresh random
        // UUID) and differ between the two runs by construction; everything else must agree exactly.
        Assert.Equal(
            noPreparer with { SessionId = "normalized", EventId = "normalized", GestureId = "normalized" },
            nullReturning with { SessionId = "normalized", EventId = "normalized", GestureId = "normalized" });
    }

    /// <summary>Models on <see cref="DeliveryObserverFailureDoesNotStopCapture"/>: a throwing hook
    /// must be exactly as harmless for the preparer as it is for the delivery observer.</summary>
    [Fact]
    public void ScreenshotDeliveryPrepareFailureDoesNotStopCaptureAndEmitsNoScreenshotId()
    {
        var seen = new List<JazzCaptureCore.ActivityEvent>();
        CaptureEngine engine = CaptureEngine.Start(Config(screenshots: true) with
        {
            DeliveryObserver = (_, e) => seen.Add(e),
            ScreenshotDeliveryPreparer = _ => throw new InvalidOperationException(),
        });

        long before = engine.EventCount;
        ArtifactAttachment frame = Screenshot().Attach(ScreenshotBytes.TinyJpeg, engine.CapturePolicy);
        string? artifactId = engine.ObserveWithArtifact(Click(1), frame, frame.Quality);

        Assert.NotNull(artifactId);
        Assert.Equal(before + 1, engine.EventCount);
        JazzCaptureCore.ActivityEvent delivered = Assert.Single(seen, e => e.EventType == "click");
        Assert.Null(delivered.ScreenshotId);
    }

    /// <summary>
    /// The engine imposes no timeout of its own — that is the host's job. This models a host budget
    /// that expired: the preparer takes a (deliberately tiny, to keep the suite fast) moment and then
    /// reports failure by returning null. The event must still be delivered.
    /// </summary>
    [Fact]
    public void SlowScreenshotDeliveryPreparerStillYieldsTheEventWithNoScreenshotId()
    {
        var seen = new List<JazzCaptureCore.ActivityEvent>();
        CaptureEngine engine = CaptureEngine.Start(Config(screenshots: true) with
        {
            DeliveryObserver = (_, e) => seen.Add(e),
            ScreenshotDeliveryPreparer = _ =>
            {
                Thread.Sleep(5);
                return null;
            },
        });

        ArtifactAttachment frame = Screenshot().Attach(ScreenshotBytes.TinyJpeg, engine.CapturePolicy);
        engine.ObserveWithArtifact(Click(1), frame, frame.Quality);

        JazzCaptureCore.ActivityEvent delivered = Assert.Single(seen, e => e.EventType == "click");
        Assert.Null(delivered.ScreenshotId);
    }

    /// <summary>
    /// Artifact-free observations must never invoke the live Files preparer.
    /// </summary>
    [Fact]
    public void ScreenshotDeliveryPreparerIsNeverInvokedForArtifactFreeObservations()
    {
        int calls = 0;
        CaptureEngine engine = CaptureEngine.Start(Config(screenshots: true) with
        {
            ScreenshotDeliveryPreparer = _ => { calls++; return "ignored"; },
        });

        engine.Observe(Click(1));
        Assert.Equal(0, calls);
    }

    [Fact]
    public void NarrationClipIsPreparedForLiveFilesAndStampsAudioFileId()
    {
        var seen = new List<JazzCaptureCore.ActivityEvent>();
        ArtifactDeliveryDescriptor? captured = null;
        CaptureEngine engine = CaptureEngine.Start(Config(screenshots: true) with
        {
            NarrationEnabled = true,
            NarrationSource = new FakeNarrationSource(),
            DeliveryObserver = (_, e) => seen.Add(e),
            ScreenshotDeliveryPreparer = d =>
            {
                captured = d;
                return "88881";
            },
        });

        engine.StartLabel("Talk through the invoice");
        engine.EndLabel();

        JazzCaptureCore.ActivityEvent narration = Assert.Single(seen, e => e.EventType == "narration");
        Assert.Equal("88881", narration.AudioFileId);
        Assert.NotNull(captured);
        Assert.Equal(NarrationAudioV1.Kind, captured!.Kind);
        Assert.Equal("audio/wav", captured.MediaType);
        Assert.Equal("88881", StringAttribute(OtlpMapper.Attributes(narration, DeliveryOtlpContext), "audio_file_id"));
    }

    [Fact]
    public void NarrationHandlerKeepsCustodyWhenTheScreenshotPreparerIsAlsoSet()
    {
        int preparerCalls = 0;
        var delivered = new List<JazzCaptureCore.ActivityEvent>();
        CaptureEngine engine = CaptureEngine.Start(NarrationConfig() with
        {
            DeliveryObserver = (_, e) => delivered.Add(e),
            ScreenshotDeliveryPreparer = _ =>
            {
                preparerCalls++;
                return "88881";
            },
            NarrationDeliveryHandler = (_, _, _) => true,
        });

        engine.StartLabel("Talk through the invoice");
        engine.EndLabel();

        Assert.Equal(0, preparerCalls);
        Assert.DoesNotContain(delivered, e => e.EventType == NarrationAudioV1.EventType);
    }

    /// <summary>
    /// Issue #84, §3.5: narration inverts prepare-early. When the handler takes custody (returns
    /// <see langword="true"/>), the narration event must never reach <c>DeliveryObserver</c> at all
    /// -- the host, not the engine, will emit it once an upload resolves. The handler is given
    /// <c>activityEvent</c> (the journal artifact id still in <c>AudioFileId</c>), not the
    /// null-rewritten <c>delivered</c> projection, because it needs that artifact id for the Files
    /// <c>artifact:</c> tag.
    /// </summary>
    [Fact]
    public void NarrationDeliveryHandlerWithholdsTheEventFromTheDeliveryObserverWhenItTakesCustody()
    {
        var delivered = new List<JazzCaptureCore.ActivityEvent>();
        ArtifactDeliveryDescriptor? capturedDescriptor = null;
        JazzCaptureCore.ActivityEvent? capturedEvent = null;
        CaptureEngine engine = CaptureEngine.Start(NarrationConfig() with
        {
            DeliveryObserver = (_, e) => delivered.Add(e),
            NarrationDeliveryHandler = (_, descriptor, activityEvent) =>
            {
                capturedDescriptor = descriptor;
                capturedEvent = activityEvent;
                return true;
            },
        });

        engine.StartLabel("Narrated task");
        engine.EndLabel();

        Assert.DoesNotContain(delivered, e => e.EventType == NarrationAudioV1.EventType);
        Assert.NotNull(capturedDescriptor);
        Assert.Equal(NarrationAudioV1.Kind, capturedDescriptor!.Kind);
        Assert.NotNull(capturedEvent);
        Assert.Equal(NarrationAudioV1.EventType, capturedEvent!.EventType);
        // The pre-null-rewrite projection: the handler gets the journal artifact id, not a Files id
        // and not null, so it can build the Files "artifact:" tag from it.
        Assert.False(string.IsNullOrEmpty(capturedEvent.AudioFileId));
        Assert.Equal(capturedDescriptor.ArtifactId, capturedEvent.AudioFileId);
    }

    /// <summary>
    /// The engine never drops an event nobody took (issue #84, §3.5): a handler that declines
    /// custody still emits the event through the ordinary observer, with <c>AudioFileId</c> null --
    /// never the journal artifact id, which a reader would mistake for a Files id.
    /// </summary>
    [Fact]
    public void WhenTheNarrationHandlerDeclinesCustodyTheEventIsStillEmittedWithNoAudioFileId()
    {
        var delivered = new List<JazzCaptureCore.ActivityEvent>();
        CaptureEngine engine = CaptureEngine.Start(NarrationConfig() with
        {
            DeliveryObserver = (_, e) => delivered.Add(e),
            NarrationDeliveryHandler = (_, _, _) => false,
        });

        engine.StartLabel("Narrated task");
        engine.EndLabel();

        JazzCaptureCore.ActivityEvent narration = Assert.Single(delivered, e => e.EventType == NarrationAudioV1.EventType);
        Assert.Null(narration.AudioFileId);
    }

    /// <summary>Same guarantee with no handler configured at all -- the ordinary, default-off
    /// profile (narration is off by default; #53 scope 4's reasoning extends to it).</summary>
    [Fact]
    public void WithNoNarrationHandlerConfiguredTheEventIsEmittedWithNoAudioFileId()
    {
        var delivered = new List<JazzCaptureCore.ActivityEvent>();
        CaptureEngine engine = CaptureEngine.Start(NarrationConfig() with
        {
            DeliveryObserver = (_, e) => delivered.Add(e),
        });

        engine.StartLabel("Narrated task");
        engine.EndLabel();

        JazzCaptureCore.ActivityEvent narration = Assert.Single(delivered, e => e.EventType == NarrationAudioV1.EventType);
        Assert.Null(narration.AudioFileId);
    }

    /// <summary>An exception from the handler is isolated exactly like one from
    /// <see cref="EngineConfig.ScreenshotDeliveryPreparer"/> or <see cref="EngineConfig.DeliveryObserver"/>:
    /// the engine still emits the event, with no <c>AudioFileId</c>, rather than letting capture
    /// itself fail.</summary>
    [Fact]
    public void AThrowingNarrationHandlerStillEmitsTheEventWithNoAudioFileId()
    {
        var delivered = new List<JazzCaptureCore.ActivityEvent>();
        CaptureEngine engine = CaptureEngine.Start(NarrationConfig() with
        {
            DeliveryObserver = (_, e) => delivered.Add(e),
            NarrationDeliveryHandler = (_, _, _) => throw new InvalidOperationException("boom"),
        });

        engine.StartLabel("Narrated task");
        engine.EndLabel();

        JazzCaptureCore.ActivityEvent narration = Assert.Single(delivered, e => e.EventType == NarrationAudioV1.EventType);
        Assert.Null(narration.AudioFileId);
    }

    /// <summary>
    /// R7 of the #84 plan: the archive/journal record is untouched by this issue and must keep
    /// carrying the journal artifact id in <c>audioFileId</c> -- it is the archive's own canonical
    /// local reference, resolved through <c>artifactRefs</c>, never a Files id. Only the live wire
    /// projection changes.
    /// </summary>
    [Fact]
    public void TheArchiveRecordStillCarriesTheJournalArtifactIdRegardlessOfCustody()
    {
        CaptureEngine engine = CaptureEngine.Start(NarrationConfig() with
        {
            NarrationDeliveryHandler = (_, _, _) => true,
        });

        engine.StartLabel("Narrated task");
        engine.EndLabel();
        engine.Stop();
        engine.ConfirmAndExport(QueueDir());

        JsonObject narrationPayload = Assert.Single(
            ActivityPayloads(engine),
            payload => (string?)payload["eventType"] == NarrationAudioV1.EventType);
        Assert.False(string.IsNullOrEmpty((string?)narrationPayload["audioFileId"]));

        JsonObject narrationArtifact = Assert.Single(
            Artifacts(engine),
            artifact => (string?)artifact["kind"] == NarrationAudioV1.Kind);
        Assert.Equal((string?)narrationArtifact["artifactId"], (string?)narrationPayload["audioFileId"]);
    }

    private EngineConfig NarrationConfig() => Config(screenshots: false) with
    {
        NarrationEnabled = true,
        NarrationSource = SingleClipNarrator(),
    };

    private FakeNarrationSource SingleClipNarrator()
    {
        var source = new FakeNarrationSource();
        source.ThenStart(NarrationStartResult.Started)
            .ThenSeal(NarrationSealResult.Sealed(new NarrationClip(
                _clock.Next().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
                _clock.Next().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
                NarrationWave.Wrap(new byte[320]),
                NarrationWave.MediaType)));
        return source;
    }

    /// <summary>
    /// The descriptor must carry the journal's own digest and length — not an independently
    /// recomputed one — plus the four ids a Files tag needs to correlate back to this archive,
    /// capture, session and artifact.
    /// </summary>
    [Fact]
    public void ScreenshotDeliveryDescriptorCarriesTheJournalDigestLengthAndCorrelationIds()
    {
        ArtifactDeliveryDescriptor? captured = null;
        CaptureEngine engine = CaptureEngine.Start(Config(screenshots: true) with
        {
            ScreenshotDeliveryPreparer = d => { captured = d; return null; },
        });

        ArtifactAttachment frame = Screenshot().Attach(ScreenshotBytes.TinyJpeg, engine.CapturePolicy);
        string? artifactId = engine.ObserveWithArtifact(Click(1), frame, frame.Quality);
        engine.Stop();
        engine.ConfirmAndExport(QueueDir());

        Assert.NotNull(captured);
        JsonObject artifact = Assert.Single(Artifacts(engine));
        JsonObject content = (JsonObject)artifact["content"]!;

        // Read the digest and length back from the artifact document the journal itself produced,
        // rather than recomputing SHA-256 in the test: that is what makes this test fail if the
        // descriptor and the journal were ever to disagree.
        Assert.Equal((string?)content["sha256"], captured!.Sha256);
        Assert.Equal((long)content["byteLength"]!, captured.ByteLength);
        Assert.Equal(ScreenshotBytes.TinyJpeg.Length, captured.ByteLength);

        Assert.Equal(engine.Identity.ArchiveId, captured.ArchiveId);
        Assert.Equal(engine.Identity.CaptureId, captured.CaptureId);
        Assert.Equal(engine.Identity.SessionId, captured.SessionId);
        Assert.Equal(artifactId, captured.ArtifactId);
    }

    /// <summary>
    /// The whole reason <c>Append</c> snapshots the caller's buffer before the first durability
    /// boundary: a host that keeps writing into its own array after the call returns must never be
    /// able to change what the descriptor already reported.
    /// </summary>
    [Fact]
    public void ScreenshotDeliveryDescriptorBytesAreInsulatedFromCallerMutation()
    {
        byte[] mutable = ScreenshotBytes.TinyJpeg;
        ArtifactDeliveryDescriptor? captured = null;
        CaptureEngine engine = CaptureEngine.Start(Config(screenshots: true) with
        {
            ScreenshotDeliveryPreparer = d => { captured = d; return null; },
        });

        ArtifactAttachment frame = Screenshot().Attach(mutable, engine.CapturePolicy);
        engine.ObserveWithArtifact(Click(1), frame, frame.Quality);

        Assert.NotNull(captured);
        byte[] beforeMutation = captured!.Bytes.ToArray();

        for (int i = 0; i < mutable.Length; i++)
        {
            mutable[i] = unchecked((byte)(mutable[i] ^ 0xFF));
        }

        Assert.Equal(beforeMutation, captured.Bytes.ToArray());
        Assert.NotEqual(mutable, captured.Bytes.ToArray());
    }

    /// <summary>A minimal, fixed OTLP session context; only used to exercise the real mapper.</summary>
    private static readonly SessionContext DeliveryOtlpContext = new(
        SessionId: "sess-delivery",
        TraceId: "0123456789abcdef0123456789abcdef",
        SpanId: "0123456789abcdef",
        StartedAt: "2026-07-22T09:00:00.000Z",
        Kind: null,
        User: "petr",
        InstanceName: "WIN-DEV-01",
        AreaId: null,
        AreaName: null);

    private static string StringAttribute(IReadOnlyList<OtlpKeyValue> attributes, string key) =>
        attributes.Single(attribute => attribute.Key == key).Value.Text;

    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "jazz-capture-engine-" + Guid.NewGuid().ToString("n"));

    private readonly TestClock _clock = new();

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void StartAppendsSessionStartAndTheInitialCapabilityObservations()
    {
        CaptureEngine engine = CaptureEngine.Start(Config());
        engine.Stop();
        engine.ConfirmAndExport(QueueDir());

        IReadOnlyList<JsonObject> records = Records(engine);
        JsonObject first = Assert.IsType<JsonObject>(records[0]["payload"]);
        Assert.Equal("session_start", (string?)first["eventType"]);
        Assert.Equal("app://session", (string?)first["url"]);
        Assert.Equal(
            new[] { "sessionId", "eventId", "sequence", "timestamp", "eventType", "url" },
            first.Select(pair => pair.Key).ToArray());

        JsonObject[] capabilities = records
            .Where(record => (string?)record["recordType"] == CapabilityObservation.RecordType)
            .Select(record => (JsonObject)record["payload"]!)
            .ToArray();

        Assert.Equal(
            new[]
            {
                "pointer.capture", "keyboard.capture", "accessibility.context",
                "screen.capture", "audio.capture",
            },
            capabilities.Select(payload => (string?)payload["capability"]).ToArray());

        foreach (JsonObject payload in capabilities.Take(3))
        {
            Assert.Equal(CapabilityAuthorization.Granted, (string?)payload["authorizationStatus"]);
            Assert.Equal(CapabilityAvailability.Available, (string?)payload["availability"]);
            Assert.Equal(CapabilityReason.PermissionGranted, (string?)payload["reason"]);
            Assert.Equal(CapabilityTransition.Initial, (string?)payload["transition"]);
        }

        foreach (JsonObject payload in capabilities.Skip(3))
        {
            // A policy-disabled modality keeps its authorization and only loses availability.
            Assert.Equal(CapabilityAuthorization.Granted, (string?)payload["authorizationStatus"]);
            Assert.Equal(CapabilityAvailability.Unavailable, (string?)payload["availability"]);
            Assert.Equal(CapabilityReason.CaptureDisabledByPolicy, (string?)payload["reason"]);
        }
    }

    [Fact]
    public void SequencesAreStrictlyIncreasingBetweenTheSessionBoundaries()
    {
        CaptureEngine engine = CaptureEngine.Start(Config());
        engine.Observe(Click(1));
        engine.Observe(Click(2));
        engine.Observe(Click(1));
        StopResult stopped = engine.Stop();
        engine.ConfirmAndExport(QueueDir());

        JsonObject[] events = ActivityPayloads(engine);

        Assert.Equal(5, events.Length);
        Assert.Equal("session_start", (string?)events[0]["eventType"]);
        Assert.Equal("session_end", (string?)events[^1]["eventType"]);
        Assert.Equal(new long[] { 0, 1, 2, 3, 4 }, events.Select(e => (long)e["sequence"]!).ToArray());

        foreach (JsonObject payload in events)
        {
            Assert.Equal(
                Identifiers.EventId(engine.Identity.SessionId, (long)payload["sequence"]!),
                (string?)payload["eventId"]);
        }

        Assert.Equal(JournalSessionStatus.Closed, stopped.Status);
        Assert.Equal(5, stopped.ObservationCount);
        Assert.Equal(0, stopped.GapCount);
        Assert.Equal(5, stopped.CapabilityObservationCount);
    }

    [Fact]
    public void ClickCarriesTargetGestureAndDocumentContext()
    {
        CaptureEngine engine = CaptureEngine.Start(Config());
        engine.Observe(new ClickEvent
        {
            OccurredAt = _clock.Next(),
            Application = new AppIdentity(AppIdentity.AumidNamespace, Browser, "Contoso Browser", "3.2.1"),
            System = "Contoso Browser",
            TargetRole = "Button",
            TargetAccessibleName = "  Save  ",
            TargetText = "Save",
            TargetBoundingBox = new BoundingBox(10, 20, 80, 24),
            SelectedText = "quarterly",
            PageTitle = "Invoices",
            DocumentUrl = "https://contoso.example/invoices",
            ClickCount = 2,
        });
        engine.Stop();
        engine.ConfirmAndExport(QueueDir());

        JsonObject click = ActivityPayloads(engine)[1];

        Assert.Equal("click", (string?)click["eventType"]);
        Assert.Equal("app://" + Browser, (string?)click["url"]);
        Assert.Equal(2L, (long?)click["clickCount"]);
        Assert.Equal("quarterly", (string?)click["selectedText"]);
        Assert.Equal("Invoices", (string?)click["pageTitle"]);
        Assert.Equal("https://contoso.example/invoices", (string?)click["documentURL"]);
        Assert.Matches(
            "^gesture-[0-9a-f]{8}-[0-9a-f]{4}-7[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$",
            (string?)click["gestureId"]);

        var target = Assert.IsType<JsonObject>(click["target"]);
        Assert.Equal("Button", (string?)target["tag"]);
        Assert.Equal("Button", (string?)target["role"]);
        Assert.Equal("Save", (string?)target["accessibleName"]);
        // A whole coordinate round-trips through canonical JSON as an integer literal.
        Assert.Equal(80L, (long?)target["boundingBox"]!["width"]);

        var application = Assert.IsType<JsonObject>(click["application"]);
        Assert.Equal(AppIdentity.AumidNamespace, (string?)application["namespace"]);
        Assert.Equal(Browser, (string?)application["value"]);
        Assert.Equal("3.2.1", (string?)application["version"]);
    }

    [Fact]
    public void SensitiveTargetsDropTheirTextSelectionAndClipboard()
    {
        CaptureEngine engine = CaptureEngine.Start(Config());
        engine.Observe(new PasteEvent
        {
            OccurredAt = _clock.Next(),
            Application = new AppIdentity(AppIdentity.AumidNamespace, Editor),
            TargetRole = "Edit",
            TargetAccessibleName = "Password",
            TargetText = "hunter2",
            SelectedText = "hunter2",
            ClipboardText = "hunter2",
            IsSensitive = true,
        });
        engine.Stop();
        engine.ConfirmAndExport(QueueDir());

        JsonObject paste = ActivityPayloads(engine)[1];

        Assert.Equal("paste", (string?)paste["eventType"]);
        Assert.True((bool?)paste["isSensitive"]);
        Assert.False(paste.ContainsKey("clipboardText"));
        Assert.False(paste.ContainsKey("selectedText"));
        Assert.False(Assert.IsType<JsonObject>(paste["target"]).ContainsKey("text"));
    }

    [Fact]
    public void ALongSelectionIsBoundedAndAnEmptyOneIsOmitted()
    {
        // The Windows host now reads real selections through TextPattern, capped at 4000 characters
        // on the way out of the provider. This is the second bound, the one the archive relies on: a
        // user can select a whole document, and no single field may inflate a record without limit.
        CaptureEngine engine = CaptureEngine.Start(Config());
        engine.Observe(new ClickEvent
        {
            OccurredAt = _clock.Next(),
            Application = new AppIdentity(AppIdentity.AumidNamespace, Editor),
            TargetRole = "Document",
            SelectedText = new string('s', 4000),
        });
        engine.Observe(new CopyEvent
        {
            OccurredAt = _clock.Next(),
            Application = new AppIdentity(AppIdentity.AumidNamespace, Editor),
            TargetRole = "Edit",
            SelectedText = "   \n  ",
        });
        engine.Stop();
        engine.ConfirmAndExport(QueueDir());

        IReadOnlyList<JsonObject> payloads = ActivityPayloads(engine);

        string selection = Assert.IsType<string>((string?)payloads[1]["selectedText"]);
        Assert.Equal(Redaction.DefaultMaxLength + Redaction.TruncationSuffix.Length, selection.Length);
        Assert.EndsWith(Redaction.TruncationSuffix, selection, StringComparison.Ordinal);

        // A selection of nothing but whitespace is no selection: the key is omitted rather than
        // written as an empty string or a null.
        Assert.False(payloads[2].ContainsKey("selectedText"));
    }

    [Fact]
    public void TypedInputIsRedactedAndFlaggedAsMasked()
    {
        CaptureEngine engine = CaptureEngine.Start(Config());
        engine.Observe(new InputEvent
        {
            OccurredAt = _clock.Next(),
            Application = new AppIdentity(AppIdentity.AumidNamespace, Editor),
            RawText = "john@doe.com 12345678",
            TargetRole = "Edit",
            TargetAccessibleName = "Recipient",
            TargetBoundingBox = new BoundingBox(0, 0, 100, 20),
        });
        engine.Stop();
        engine.ConfirmAndExport(QueueDir());

        JsonObject input = ActivityPayloads(engine)[1];

        Assert.Equal("input", (string?)input["eventType"]);
        Assert.Equal("•••@••• ••••••••", (string?)input["value"]);
        Assert.True((bool?)input["inputMasked"]);

        var target = Assert.IsType<JsonObject>(input["target"]);
        Assert.Equal("Edit", (string?)target["role"]);
        Assert.Equal("Recipient", (string?)target["accessibleName"]);
        Assert.False(target.ContainsKey("boundingBox"));
    }

    [Fact]
    public void UnmaskedTypedInputOmitsTheInputMaskedFlag()
    {
        CaptureEngine engine = CaptureEngine.Start(Config());
        engine.Observe(new InputEvent
        {
            OccurredAt = _clock.Next(),
            Application = new AppIdentity(AppIdentity.AumidNamespace, Editor),
            RawText = "quarterly report",
            TargetRole = "Edit",
        });
        engine.Observe(new InputEvent
        {
            OccurredAt = _clock.Next(),
            Application = new AppIdentity(AppIdentity.AumidNamespace, Editor),
            RawText = "    ",
            TargetRole = "Edit",
        });
        engine.Stop();
        engine.ConfirmAndExport(QueueDir());

        JsonObject[] events = ActivityPayloads(engine);

        // The blank run produces no event at all, so only three remain.
        Assert.Equal(3, events.Length);
        Assert.Equal("quarterly report", (string?)events[1]["value"]);
        Assert.False(events[1].ContainsKey("inputMasked"));
    }

    [Fact]
    public void SecretsInTypedTextTitleAndUrlAreMaskedAndCounted()
    {
        CaptureEngine engine = CaptureEngine.Start(Config());
        engine.Observe(new InputEvent
        {
            OccurredAt = _clock.Next(),
            Application = new AppIdentity(AppIdentity.AumidNamespace, Editor),
            RawText = "deploy with AKIAIOSFODNN7EXAMPLE now",
            TargetRole = "Edit",
        });
        engine.Observe(new ScrollEvent
        {
            OccurredAt = _clock.Next(),
            Application = new AppIdentity(AppIdentity.AumidNamespace, Editor),
            PageTitle = "password=Sup3rSecret1 - Settings",
            DocumentUrl = "https://admin:hunter22@contoso.example/settings",
        });
        engine.Stop();
        engine.ConfirmAndExport(QueueDir());

        JsonObject[] events = ActivityPayloads(engine);

        Assert.Equal("deploy with [SECRET] now", (string?)events[1]["value"]);
        Assert.Equal(1L, (long?)events[1]["secretsMasked"]);
        Assert.True((bool?)events[1]["inputMasked"]);
        Assert.Equal("password=[SECRET] - Settings", (string?)events[2]["pageTitle"]);
        Assert.Equal("https://[SECRET]@contoso.example/settings", (string?)events[2]["documentURL"]);
        Assert.Equal(2L, (long?)events[2]["secretsMasked"]);
    }

    [Theory]
    [InlineData(
        "export SLACK_TOKEN xoxb-123456789012-1234567890123-AbCdEfGhIjKlMnOpQrStUvWx",
        "export SLACK_TOKEN [SECRET]")]
    [InlineData(
        "token 1234567-89012345-aB3dE6gH9jK2mN5pQ8sT1vW4yZ7bC0dE3fG6hJ9k",
        "token [SECRET]")]
    public void SecretsWithLongDigitRunsInTypedTextAreMaskedBeforeDigitMasking(string typed, string expected)
    {
        // Digit masking first would turn the 7+ digit runs into '•', and the token rules would no
        // longer match.
        CaptureEngine engine = CaptureEngine.Start(Config());
        engine.Observe(new InputEvent
        {
            OccurredAt = _clock.Next(),
            Application = new AppIdentity(AppIdentity.AumidNamespace, Editor),
            RawText = typed,
            TargetRole = "Edit",
        });
        engine.Stop();
        engine.ConfirmAndExport(QueueDir());

        JsonObject typedEvent = ActivityPayloads(engine)[1];
        Assert.Equal(expected, (string?)typedEvent["value"]);
        Assert.Equal(1L, (long?)typedEvent["secretsMasked"]);
        Assert.True((bool?)typedEvent["inputMasked"]);
    }

    [Fact]
    public void SecretsMaskedIsOmittedWhenNothingWasReplaced()
    {
        CaptureEngine engine = CaptureEngine.Start(Config());
        engine.Observe(new InputEvent
        {
            OccurredAt = _clock.Next(),
            Application = new AppIdentity(AppIdentity.AumidNamespace, Editor),
            RawText = "quarterly report",
            TargetRole = "Edit",
        });
        engine.Stop();
        engine.ConfirmAndExport(QueueDir());

        Assert.False(ActivityPayloads(engine)[1].ContainsKey("secretsMasked"));
    }

    [Theory]
    [InlineData(false, false, "deploy with AKIAIOSFODNN7EXAMPLE now")]
    [InlineData(false, true, "deploy with [SECRET] now")]
    [InlineData(true, false, "deploy with [SECRET] now")]
    public void MaskSecretsSettingCanBeForcedOn(bool maskSecrets, bool forceMaskSecrets, string expected)
    {
        // MaskSecrets defaults to true, so the default row is covered by the test above.
        CaptureEngine engine = CaptureEngine.Start(Config() with
        {
            MaskSecrets = maskSecrets,
            ForceMaskSecrets = forceMaskSecrets,
        });
        engine.Observe(new InputEvent
        {
            OccurredAt = _clock.Next(),
            Application = new AppIdentity(AppIdentity.AumidNamespace, Editor),
            RawText = "deploy with AKIAIOSFODNN7EXAMPLE now",
            TargetRole = "Edit",
        });
        engine.Stop();
        engine.ConfirmAndExport(QueueDir());

        Assert.Equal(expected, (string?)ActivityPayloads(engine)[1]["value"]);
    }

    [Fact]
    public void KeydownCarriesTheComboAsValueAndNoTarget()
    {
        CaptureEngine engine = CaptureEngine.Start(Config());
        engine.Observe(new KeydownEvent
        {
            OccurredAt = _clock.Next(),
            Application = new AppIdentity(AppIdentity.AumidNamespace, Editor),
            ComboName = "Ctrl+S",
        });
        engine.Stop();
        engine.ConfirmAndExport(QueueDir());

        JsonObject keydown = ActivityPayloads(engine)[1];

        Assert.Equal("keydown", (string?)keydown["eventType"]);
        Assert.Equal("Ctrl+S", (string?)keydown["value"]);
        Assert.False(keydown.ContainsKey("target"));
        Assert.False(keydown.ContainsKey("inputMasked"));
    }

    [Fact]
    public void ScrollOmitsClickCountAndGestureIdentity()
    {
        CaptureEngine engine = CaptureEngine.Start(Config());
        engine.Observe(new ScrollEvent
        {
            OccurredAt = _clock.Next(),
            Application = new AppIdentity(AppIdentity.AumidNamespace, Browser),
            TargetRole = "Document",
            PageTitle = "Invoices",
            DocumentUrl = "https://contoso.example/invoices",
        });
        engine.Stop();
        engine.ConfirmAndExport(QueueDir());

        JsonObject scroll = ActivityPayloads(engine)[1];

        Assert.Equal("scroll", (string?)scroll["eventType"]);
        Assert.True(scroll.ContainsKey("target"));
        Assert.Equal("Invoices", (string?)scroll["pageTitle"]);
        Assert.False(scroll.ContainsKey("clickCount"));
        Assert.False(scroll.ContainsKey("gestureId"));
    }

    /// <summary>
    /// A long page URL survives whole. The free-text sanitizer would cut it at
    /// <see cref="Redaction.DefaultMaxLength"/> and append an ellipsis, producing an address that
    /// resolves to nothing while still looking like a location — and disagreeing with the macOS
    /// client, which applies no length bound at all. Both the click and the scroll path are checked,
    /// because both carry the field and each projects it separately.
    /// </summary>
    [Fact]
    public void ALongDocumentUrlIsCarriedWholeRatherThanTruncated()
    {
        string url = "https://contoso.example/invoices/"
            + new string('a', Redaction.DefaultMaxLength)
            + "/detail";
        Assert.True(url.Length > Redaction.DefaultMaxLength);

        CaptureEngine engine = CaptureEngine.Start(Config());
        engine.Observe(new ClickEvent
        {
            OccurredAt = _clock.Next(),
            Application = new AppIdentity(AppIdentity.AumidNamespace, Browser),
            TargetRole = "Button",
            DocumentUrl = url,
        });
        engine.Observe(new ScrollEvent
        {
            OccurredAt = _clock.Next(),
            Application = new AppIdentity(AppIdentity.AumidNamespace, Browser),
            TargetRole = "Document",
            DocumentUrl = url,
        });
        engine.Stop();
        engine.ConfirmAndExport(QueueDir());

        JsonObject[] events = ActivityPayloads(engine);
        foreach (JsonObject payload in events.Skip(1).Take(2))
        {
            Assert.Equal(url, (string?)payload["documentURL"]);
            Assert.DoesNotContain(Redaction.TruncationSuffix, (string?)payload["documentURL"]);
        }
    }

    /// <summary>An empty or whitespace-only URL is still absent rather than blank.</summary>
    [Fact]
    public void ABlankDocumentUrlIsOmittedEntirely()
    {
        CaptureEngine engine = CaptureEngine.Start(Config());
        engine.Observe(new ClickEvent
        {
            OccurredAt = _clock.Next(),
            Application = new AppIdentity(AppIdentity.AumidNamespace, Browser),
            TargetRole = "Button",
            DocumentUrl = "   ",
        });
        engine.Stop();
        engine.ConfirmAndExport(QueueDir());

        Assert.False(ActivityPayloads(engine)[1].ContainsKey("documentURL"));
    }

    [Fact]
    public void DragCarriesItsReleasePoint()
    {
        CaptureEngine engine = CaptureEngine.Start(Config());
        engine.Observe(new DragEvent
        {
            OccurredAt = _clock.Next(),
            Application = new AppIdentity(AppIdentity.AumidNamespace, Editor),
            TargetRole = "Text",
            DragEndX = 420.5,
            DragEndY = 96,
        });
        engine.Stop();
        engine.ConfirmAndExport(QueueDir());

        JsonObject drag = ActivityPayloads(engine)[1];

        Assert.Equal("drag", (string?)drag["eventType"]);
        Assert.Equal(420.5d, (double?)drag["dragEnd"]!["x"]);
        Assert.Equal(96L, (long?)drag["dragEnd"]!["y"]);
        Assert.Equal(1L, (long?)drag["clickCount"]);
    }

    [Fact]
    public void NavigateCarriesNoTargetPageTitleOrDocumentUrl()
    {
        CaptureEngine engine = CaptureEngine.Start(Config());
        engine.Observe(new NavigateEvent
        {
            OccurredAt = _clock.Next(),
            Application = new AppIdentity(AppIdentity.AumidNamespace, Browser, "Contoso Browser"),
            System = "Contoso Browser",
        });
        engine.Stop();
        engine.ConfirmAndExport(QueueDir());

        JsonObject navigate = ActivityPayloads(engine)[1];

        Assert.Equal("navigate", (string?)navigate["eventType"]);
        Assert.Equal("app://" + Browser, (string?)navigate["url"]);
        Assert.Equal("Contoso Browser", (string?)navigate["system"]);
        Assert.False(navigate.ContainsKey("target"));
        Assert.False(navigate.ContainsKey("pageTitle"));
        Assert.False(navigate.ContainsKey("documentURL"));
    }

    [Fact]
    public void DenylistedApplicationsBecomeExplicitGaps()
    {
        CaptureEngine engine = CaptureEngine.Start(Config(SecretApp));
        engine.Observe(new NavigateEvent
        {
            OccurredAt = _clock.Next(),
            Application = new AppIdentity(AppIdentity.AumidNamespace, "contoso.VAULT"),
        });
        engine.Observe(Click(1));
        StopResult stopped = engine.Stop();
        engine.ConfirmAndExport(QueueDir());

        Assert.Equal(1, stopped.GapCount);
        Assert.Equal(3, stopped.ObservationCount);

        JsonObject commit = ReadDocument(Path.Combine(SessionDir(engine), "commit.json"));
        var gap = Assert.IsType<JsonObject>(Assert.Single(Assert.IsType<JsonArray>(commit["gaps"])));
        Assert.Equal(GapReasons.IntentionallyOmitted, (string?)gap["reason"]);
        Assert.Equal(CaptureGapDetails.ApplicationDenylist, (string?)gap["detail"]);
        Assert.Equal(1L, (long?)gap["firstSequence"]);
        Assert.Equal(1L, (long?)gap["lastSequence"]);
    }

    [Fact]
    public void EventsWithoutAnApplicationOwnerBecomeExplicitGaps()
    {
        CaptureEngine engine = CaptureEngine.Start(Config());
        engine.Observe(new ClickEvent { OccurredAt = _clock.Next(), TargetRole = "Button" });
        engine.Observe(new ClickEvent
        {
            OccurredAt = _clock.Next(),
            Application = new AppIdentity(AppIdentity.AumidNamespace, "   "),
        });
        StopResult stopped = engine.Stop();
        engine.ConfirmAndExport(QueueDir());

        // Two adjacent single-position gaps that agree are coalesced into one interval.
        Assert.Equal(1, stopped.GapCount);

        JsonObject commit = ReadDocument(Path.Combine(SessionDir(engine), "commit.json"));
        var gap = Assert.IsType<JsonObject>(Assert.Single(Assert.IsType<JsonArray>(commit["gaps"])));

        Assert.Equal(GapReasons.IntentionallyOmitted, (string?)gap["reason"]);
        Assert.Equal(CaptureGapDetails.OwnerUnavailable, (string?)gap["detail"]);
        Assert.Equal(1L, (long?)gap["firstSequence"]);
        Assert.Equal(2L, (long?)gap["lastSequence"]);
    }

    [Fact]
    public void InteractionsWithTheCaptureClientsOwnUiBecomeExplicitGaps()
    {
        CaptureEngine engine = CaptureEngine.Start(Config());
        engine.Observe(Click(1));
        engine.ObserveOwnWindowInteraction();
        engine.Observe(Click(1));
        StopResult stopped = engine.Stop();
        engine.ConfirmAndExport(QueueDir());

        Assert.Equal(1, stopped.GapCount);
        Assert.Equal(4, stopped.ObservationCount);

        JsonObject commit = ReadDocument(Path.Combine(SessionDir(engine), "commit.json"));
        var gap = Assert.IsType<JsonObject>(Assert.Single(Assert.IsType<JsonArray>(commit["gaps"])));
        Assert.Equal(GapReasons.IntentionallyOmitted, (string?)gap["reason"]);
        Assert.Equal(CaptureGapDetails.DesktopClientUi, (string?)gap["detail"]);

        // The gap sits between the two retained clicks, so the omission is positioned, not just noted.
        Assert.Equal(2L, (long?)gap["firstSequence"]);
        Assert.Equal(2L, (long?)gap["lastSequence"]);
    }

    [Fact]
    public void OwnWindowGapsAreRefusedAfterStop()
    {
        CaptureEngine engine = CaptureEngine.Start(Config());
        engine.Stop();

        Assert.Throws<InvalidOperationException>(() => engine.ObserveOwnWindowInteraction());
    }

    [Fact]
    public void ALabelStampsEveryObservationBetweenItsBoundaries()
    {
        CaptureEngine engine = CaptureEngine.Start(Config());
        engine.Observe(Click(1));
        engine.StartLabel("  Approve the invoice  ");
        LabelSegment open = Assert.IsType<LabelSegment>(engine.OpenLabel);
        engine.Observe(Click(1));
        engine.EndLabel();
        engine.Observe(Click(1));
        engine.Stop();
        engine.ConfirmAndExport(QueueDir());

        Assert.Null(engine.OpenLabel);
        Assert.Matches("^l-[0-9a-f]{8}-[0-9a-f]{4}-7[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$", open.LabelId);
        // The declared text is trimmed, which is also what reaches the label document.
        Assert.Equal("Approve the invoice", open.Text);

        JsonObject[] events = ActivityPayloads(engine);
        Assert.Equal(
            new[]
            {
                "session_start", "click", "label_start", "click", "label_end", "click", "session_end",
            },
            events.Select(payload => (string?)payload["eventType"]).ToArray());

        // Only the events inside the brackets carry the label; the ones outside must stay unbound.
        Assert.Equal(
            new bool[] { false, false, true, true, true, false, false },
            events.Select(payload => payload.ContainsKey("labelId")).ToArray());

        foreach (JsonObject inside in events[2..5])
        {
            Assert.Equal(open.LabelId, (string?)inside["labelId"]);
            Assert.Equal("Approve the invoice", (string?)inside["label"]);
        }
    }

    [Fact]
    public void LabelBoundariesBelongToTheSessionAndNameOnlyTheirLabel()
    {
        CaptureEngine engine = CaptureEngine.Start(Config());
        engine.StartLabel("Reconcile the ledger");
        engine.EndLabel();
        engine.Stop();
        engine.ConfirmAndExport(QueueDir());

        JsonObject[] events = ActivityPayloads(engine);
        foreach (JsonObject boundary in new[] { events[1], events[2] })
        {
            Assert.Equal(CaptureEngine.SessionUrl, (string?)boundary["url"]);
            Assert.Equal(
                new[]
                {
                    "sessionId", "eventId", "sequence", "timestamp", "eventType", "url",
                    "labelId", "label",
                },
                boundary.Select(pair => pair.Key).ToArray());
        }

        Assert.Equal("label_start", (string?)events[1]["eventType"]);
        Assert.Equal("label_end", (string?)events[2]["eventType"]);
    }

    [Fact]
    public void DeclaringASecondLabelClosesTheFirstOne()
    {
        CaptureEngine engine = CaptureEngine.Start(Config());
        engine.StartLabel("Open the case");
        string? first = engine.OpenLabel?.LabelId;
        engine.StartLabel("Bill the case");
        string? second = engine.OpenLabel?.LabelId;
        engine.Stop();
        engine.ConfirmAndExport(QueueDir());

        Assert.NotNull(first);
        Assert.NotEqual(first, second);

        JsonObject[] events = ActivityPayloads(engine);
        Assert.Equal(
            new[] { "session_start", "label_start", "label_end", "label_start", "label_end", "session_end" },
            events.Select(payload => (string?)payload["eventType"]).ToArray());

        // The closing boundary of the first label precedes the opening boundary of the second, so
        // the two segments abut rather than nest.
        Assert.Equal(first, (string?)events[2]["labelId"]);
        Assert.Equal(second, (string?)events[3]["labelId"]);

        JsonObject[] labels = Labels(engine);
        Assert.Equal(new[] { first, second }, labels.Select(label => (string?)label["labelId"]).ToArray());
        Assert.All(labels, label => Assert.Equal("closed", (string?)label["status"]));
    }

    [Fact]
    public void StopClosesAnOpenLabelBeforeTheSessionEnds()
    {
        CaptureEngine engine = CaptureEngine.Start(Config());
        engine.StartLabel("Fix the mismatch");
        engine.Observe(Click(1));
        engine.Stop();
        engine.ConfirmAndExport(QueueDir());

        Assert.Null(engine.OpenLabel);

        JsonObject[] events = ActivityPayloads(engine);
        Assert.Equal(
            new[] { "session_start", "label_start", "click", "label_end", "session_end" },
            events.Select(payload => (string?)payload["eventType"]).ToArray());

        // Auto-closing is what keeps the segment 'closed' rather than 'interrupted': a capture the
        // user stopped normally never leaves a label dangling.
        JsonObject label = Assert.Single(Labels(engine));
        Assert.Equal("closed", (string?)label["status"]);
    }

    [Fact]
    public void AnEndStateIsRecordedOnTheClosingBoundaryAndOnTheLabel()
    {
        CaptureEngine engine = CaptureEngine.Start(Config());
        engine.StartLabel("Book the monthly orders");
        engine.EndLabel("  All orders are booked and the list has no open items.  ");
        engine.Stop();
        engine.ConfirmAndExport(QueueDir());

        JsonObject[] events = ActivityPayloads(engine);
        Assert.Null(events[1]["labelEndState"]);
        Assert.Equal("label_end", (string?)events[2]["eventType"]);
        Assert.Equal(
            "All orders are booked and the list has no open items.",
            (string?)events[2]["labelEndState"]);

        JsonObject label = Assert.Single(Labels(engine));
        var endState = Assert.IsType<JsonObject>(label["endState"]);
        Assert.Equal("All orders are booked and the list has no open items.", (string?)endState["text"]);
        Assert.Equal((string?)events[2]["timestamp"], (string?)endState["declaredAt"]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public void ASkippedEndStateLeavesNoTrace(string? skipped)
    {
        CaptureEngine engine = CaptureEngine.Start(Config());
        engine.StartLabel("Book the monthly orders");
        engine.EndLabel(skipped);
        engine.Stop();
        engine.ConfirmAndExport(QueueDir());

        Assert.All(ActivityPayloads(engine), payload => Assert.False(payload.ContainsKey("labelEndState")));
        Assert.False(Assert.Single(Labels(engine)).ContainsKey("endState"));
    }

    [Fact]
    public void ALongEndStateIsBoundedToTheContractLimit()
    {
        CaptureEngine engine = CaptureEngine.Start(Config());
        engine.StartLabel("Book the monthly orders");
        engine.EndLabel(new string('x', 5000));
        engine.Stop();
        engine.ConfirmAndExport(QueueDir());

        string text = (string)Assert.IsType<JsonObject>(Assert.Single(Labels(engine))["endState"])["text"]!;
        Assert.Equal(1000, text.Length);
        Assert.EndsWith(Redaction.TruncationSuffix, text, StringComparison.Ordinal);
    }

    [Fact]
    public void EndingALabelWithoutOneOpenChangesNothing()
    {
        CaptureEngine engine = CaptureEngine.Start(Config());
        engine.EndLabel();
        engine.StartLabel("Only label");
        engine.EndLabel();
        engine.EndLabel();
        engine.Stop();
        engine.ConfirmAndExport(QueueDir());

        Assert.Equal(
            new[] { "session_start", "label_start", "label_end", "session_end" },
            ActivityPayloads(engine).Select(payload => (string?)payload["eventType"]).ToArray());
        Assert.Single(Labels(engine));
    }

    [Fact]
    public void NarrationOffEndsTheLabelWithoutAnEndStateAndStopsTheMicrophone()
    {
        var narrator = new FakeNarrationSource();
        CaptureEngine engine = CaptureEngine.Start(Config(screenshots: false) with
        {
            NarrationEnabled = true,
            NarrationSource = narrator,
        });
        engine.StartLabel("Talk through the invoice");
        Assert.True(engine.IsNarrationRecording);

        // The policy end: no prompt, so no end state.
        engine.EndLabel();
        Assert.False(engine.IsNarrationRecording);
        Assert.False(narrator.IsRecording);
        Assert.Equal(1, narrator.SealCount);

        // An end-state prompt that was already open answers late. The label is closed, so the
        // answer changes nothing and the microphone stays off.
        engine.EndLabel("All invoices are booked.");
        Assert.Equal(1, narrator.SealCount);
        engine.Stop();
        engine.ConfirmAndExport(QueueDir());

        Assert.False(Assert.Single(Labels(engine)).ContainsKey("endState"));
        Assert.All(ActivityPayloads(engine), payload => Assert.False(payload.ContainsKey("labelEndState")));
    }

    [Fact]
    public void ALabelledArchiveResolvesEveryIntervalEndpointToARealObservation()
    {
        CaptureEngine engine = CaptureEngine.Start(Config());
        engine.StartLabel("Post the journal entry");
        engine.Observe(Click(1));
        engine.EndLabel();
        engine.Stop();
        engine.ConfirmAndExport(QueueDir());

        IReadOnlyList<JsonObject> records = Records(engine);
        JsonObject label = Assert.Single(Labels(engine));

        Assert.Equal(1L, (long?)label["schemaVersion"]);
        Assert.Equal(engine.Identity.CaptureId, (string?)label["captureId"]);
        Assert.Equal("closed", (string?)label["status"]);

        var declaration = Assert.IsType<JsonObject>(label["declaration"]);
        Assert.Equal("Post the journal entry", (string?)declaration["text"]);
        Assert.Equal(engine.Identity.ActorId, (string?)declaration["declaredByActorId"]);
        Assert.Equal("free_text", (string?)declaration["mode"]);

        var provenance = Assert.IsType<JsonObject>(label["provenance"]);
        Assert.Equal("declared", (string?)provenance["factClass"]);
        Assert.Equal(
            new[] { engine.Identity.SourceId },
            Assert.IsType<JsonArray>(provenance["sources"]).Select(node => (string?)node).ToArray());
        Assert.Empty(Assert.IsType<JsonArray>(label["narrationArtifactRefs"]));

        // Both endpoints must be observations of this capture sitting at exactly the sequence the
        // interval claims — the invariant the contract validator enforces.
        var interval = Assert.IsType<JsonObject>(label["interval"]);
        JsonObject start = Endpoint(records, (string?)interval["startObservationId"]);
        JsonObject end = Endpoint(records, (string?)interval["endObservationId"]);
        Assert.Equal((long?)interval["startStreamSequence"], (long?)start["streamSequence"]);
        Assert.Equal((long?)interval["endStreamSequence"], (long?)end["streamSequence"]);
        Assert.True((long)interval["endStreamSequence"]! >= (long)interval["startStreamSequence"]!);
        Assert.Equal("label_start", (string?)start["payload"]!["eventType"]);
        Assert.Equal("label_end", (string?)end["payload"]!["eventType"]);
    }

    [Fact]
    public void LabelledObservationsCarryTheLabelOnTheirEnvelopeToo()
    {
        CaptureEngine engine = CaptureEngine.Start(Config());
        engine.Observe(Click(1));
        engine.StartLabel("Attach the receipt");
        engine.Observe(Click(1));
        engine.EndLabel();
        engine.Stop();
        engine.ConfirmAndExport(QueueDir());

        string labelId = (string)Assert.Single(Labels(engine))["labelId"]!;
        JsonObject[] activity = Records(engine)
            .Where(record => (string?)record["recordType"] == ArchiveContracts.ActivityEventRecordType)
            .ToArray();

        Assert.Equal(
            new[]
            {
                Array.Empty<string>(),
                Array.Empty<string>(),
                new[] { labelId },
                new[] { labelId },
                new[] { labelId },
                Array.Empty<string>(),
            },
            activity
                .Select(record => Assert.IsType<JsonArray>(record["labelRefs"])
                    .Select(node => (string)node!)
                    .ToArray())
                .ToArray());
    }

    [Fact]
    public void AnUnlabelledCaptureWritesNoLabelDocumentAtAll()
    {
        CaptureEngine engine = CaptureEngine.Start(Config());
        engine.Observe(Click(1));
        engine.Stop();
        engine.ConfirmAndExport(QueueDir());

        // An absent file is how the format says "nothing was declared"; an empty one would still
        // enter the inventory and change the content digest of an otherwise identical capture.
        Assert.False(File.Exists(Path.Combine(SessionDir(engine), ArchiveWriter.LabelsFileName)));

        JsonObject inventory = ReadDocument(Path.Combine(engine.ArchiveDirectory!, "inventory.json"));
        Assert.DoesNotContain(
            Assert.IsType<JsonArray>(inventory["entries"]).Select(entry => (string?)entry!["path"]),
            path => path!.EndsWith(ArchiveWriter.LabelsFileName, StringComparison.Ordinal));
    }

    [Fact]
    public void LabelsEnterTheInventoryAndThereforeTheContentDigest()
    {
        CaptureEngine engine = CaptureEngine.Start(Config());
        engine.StartLabel("Close the period");
        engine.Stop();
        engine.ConfirmAndExport(QueueDir());

        string relative = "sessions/" + engine.Identity.SessionId + "/" + ArchiveWriter.LabelsFileName;
        JsonObject inventory = ReadDocument(Path.Combine(engine.ArchiveDirectory!, "inventory.json"));
        JsonObject entry = Assert.Single(
            Assert.IsType<JsonArray>(inventory["entries"]).Select(node => (JsonObject)node!),
            candidate => (string?)candidate["path"] == relative);

        string file = Path.Combine(SessionDir(engine), ArchiveWriter.LabelsFileName);
        Assert.Equal(JazzArchiveContainer.Sha256File(file), (string?)entry["sha256"]);

        byte[] bytes = File.ReadAllBytes(file);
        Assert.NotEqual(0xEF, bytes[0]);
        Assert.Equal((byte)'\n', bytes[^1]);
        Assert.DoesNotContain((byte)'\r', bytes);
    }

    [Fact]
    public void BlankLabelTextIsRefusedAndLabelsNeedARecordingCapture()
    {
        CaptureEngine engine = CaptureEngine.Start(Config());
        Assert.Throws<ArgumentException>(() => engine.StartLabel("   "));
        Assert.Throws<ArgumentException>(() => engine.StartLabel(string.Empty));
        engine.Stop();

        Assert.Throws<InvalidOperationException>(() => engine.StartLabel("too late"));
        Assert.Throws<InvalidOperationException>(() => engine.EndLabel());
    }

    [Fact]
    public void LongLabelTextIsBoundedLikeEveryOtherFreeTextField()
    {
        CaptureEngine engine = CaptureEngine.Start(Config());
        engine.StartLabel(new string('x', Redaction.DefaultMaxLength + 40));
        engine.Stop();
        engine.ConfirmAndExport(QueueDir());

        var declared = (string)Assert.Single(Labels(engine))["declaration"]!["text"]!;
        Assert.Equal(Redaction.DefaultMaxLength + Redaction.TruncationSuffix.Length, declared.Length);
        Assert.EndsWith(Redaction.TruncationSuffix, declared, StringComparison.Ordinal);
    }

    [Fact]
    public void CapabilityTransitionsAreRecordedOnceAndShapeTheManifestSource()
    {
        CaptureEngine engine = CaptureEngine.Start(Config());
        var failed = new CapabilitySample(
            Capability.AccessibilityContext,
            CapabilityAuthorization.Granted,
            CapabilityAvailability.Unavailable,
            CapabilityReason.SourceFailure,
            "UI Automation timed out");
        engine.ObserveCapability(failed);
        engine.ObserveCapability(failed);
        engine.Stop();
        engine.ConfirmAndExport(QueueDir());

        JsonObject[] capabilities = Records(engine)
            .Where(record => (string?)record["recordType"] == CapabilityObservation.RecordType)
            .Select(record => (JsonObject)record["payload"]!)
            .ToArray();

        Assert.Equal(6, capabilities.Length);
        Assert.Equal(CapabilityTransition.SourceFailed, (string?)capabilities[^1]["transition"]);

        JsonObject manifest = ReadDocument(Path.Combine(engine.ArchiveDirectory!, "manifest.json"));
        var source = Assert.IsType<JsonObject>(Assert.IsType<JsonArray>(manifest["sources"])[0]);

        Assert.Equal(
            new[] { "pointer.capture", "keyboard.capture", "session_boundaries" },
            Assert.IsType<JsonArray>(source["capabilities"]).Select(node => (string?)node).ToArray());

        (string? Capability, string? Reason)[] unavailable = Assert
            .IsType<JsonArray>(source["unavailableCapabilities"])
            .Select(node => ((string?)node!["capability"], (string?)node["reason"]))
            .ToArray();

        Assert.Equal(
            new (string?, string?)[]
            {
                ("accessibility.context", "temporarily_unavailable"),
                ("screen.capture", "disabled_by_policy"),
                ("audio.capture", "disabled_by_policy"),
            },
            unavailable);
    }

    [Fact]
    public void RejectFinalizesNothingAndQueuesNothing()
    {
        CaptureEngine engine = CaptureEngine.Start(Config());
        engine.Observe(Click(1));
        engine.Stop();
        engine.Reject("contains a customer password");

        string queue = QueueDir();
        Directory.CreateDirectory(queue);

        Assert.Equal(EngineState.Rejected, engine.State);
        Assert.Null(engine.ArchiveDirectory);
        Assert.Empty(Directory.GetFiles(queue, "*", SearchOption.AllDirectories));
        Assert.False(Directory.Exists(Path.Combine(_root, "archives")));

        // The evidence itself is retained: the journal claim survives a rejection.
        Assert.True(Directory.Exists(
            Path.Combine(_root, CaptureJournal.StateRootName, engine.Identity.ArchiveId)));

        // And so does the decision, as the same contract assertion an accepted archive would carry.
        // A refused capture is never finalized, so this is the only place its review can live — but
        // it is the contract's format under the contract's file name, not a private side record.
        JsonObject rejection = Assert.Single(DraftAssertions(engine));
        Assert.Equal("reject", (string?)rejection["decision"]);
        Assert.Equal("contains a customer password", (string?)rejection["reason"]);
        Assert.Equal("archive", (string?)rejection["target"]!["kind"]);
        Assert.Equal(engine.Identity.ArchiveId, (string?)rejection["target"]!["id"]);
        Assert.Equal("archive", (string?)rejection["scope"]);
        Assert.Equal(engine.Identity.ActorId, (string?)rejection["authoredByActorId"]);
        Assert.Equal("declared", (string?)rejection["provenance"]!["factClass"]);
        Assert.False(rejection.ContainsKey("value"));
        Assert.False(rejection.ContainsKey("supersedes"));

        Assert.Throws<InvalidOperationException>(() => engine.ConfirmAndExport(queue));
    }

    /// <summary>
    /// The confirmation is the archive's own record of having been reviewed. Anything less — a note
    /// beside the package, a file the format does not know — leaves a reader unable to tell a
    /// confirmed capture from one nobody ever looked at.
    /// </summary>
    [Fact]
    public void ConfirmingWritesTheDecisionAsAnAssertionInsideTheArchive()
    {
        CaptureEngine engine = CaptureEngine.Start(Config());
        engine.Observe(Click(1));
        engine.Stop();
        engine.ConfirmAndExport(QueueDir());

        JsonObject confirmation = Assert.Single(Assertions(engine));

        Assert.Equal(
            new[]
            {
                "schemaVersion",
                "assertionId",
                "target",
                "decision",
                "authoredByActorId",
                "authoredAt",
                "baseRevision",
                "scope",
                "provenance",
            },
            confirmation.Select(pair => pair.Key).ToArray());

        Assert.Equal(1L, (long?)confirmation["schemaVersion"]);
        Assert.StartsWith("asrt-", (string?)confirmation["assertionId"], StringComparison.Ordinal);
        Assert.Equal("confirm", (string?)confirmation["decision"]);
        Assert.Equal(engine.Identity.ArchiveId, (string?)confirmation["target"]!["id"]);
        Assert.False(((JsonObject)confirmation["target"]!).ContainsKey("path"));
        Assert.Equal(engine.Identity.ActorId, (string?)confirmation["authoredByActorId"]);
        Assert.Equal("archive", (string?)confirmation["scope"]);
        Assert.Equal("declared", (string?)confirmation["provenance"]!["factClass"]);

        // The revision the reviewer decided about is the one the manifest carries.
        JsonObject manifest = ReadDocument(Path.Combine(engine.ArchiveDirectory!, "manifest.json"));
        Assert.Equal((long?)manifest["revision"], (long?)confirmation["baseRevision"]);

        // The overlay is a canonical file like any other, so the inventory — and through it the
        // content digest — closes over the decision rather than around it.
        string relative = "sessions/" + engine.Identity.SessionId + "/" + ArchiveWriter.AssertionsFileName;
        JsonObject inventory = ReadDocument(Path.Combine(engine.ArchiveDirectory!, "inventory.json"));
        Assert.Contains(
            Assert.IsType<JsonArray>(inventory["entries"]).Select(entry => (string?)entry!["path"]),
            path => path == relative);

        // The draft-side overlay the reviewer wrote and the archive-side one the writer sealed are
        // the same bytes: finalization copies the decision, it does not restate it.
        Assert.Equal(
            File.ReadAllBytes(Path.Combine(
                _root,
                CaptureJournal.StateRootName,
                engine.Identity.ArchiveId,
                ArchiveReviewLog.FileName)),
            File.ReadAllBytes(Path.Combine(SessionDir(engine), ArchiveWriter.AssertionsFileName)));
    }

    /// <summary>
    /// A correction is an overlay, never a rewrite: the observation the reviewer disagrees with comes
    /// out of the archive exactly as it was captured, and the disagreement sits beside it. Confirming
    /// afterwards supersedes the correction rather than erasing it, so the archive carries the whole
    /// chain and a reader can see what was decided in what order.
    /// </summary>
    [Fact]
    public void ACorrectionIsSupersededByTheConfirmationThatFollowsIt()
    {
        CaptureEngine engine = CaptureEngine.Start(Config());
        engine.Observe(Click(1));
        engine.Stop();
        engine.Correct("the second click was on Cancel, not Save");

        // Correcting leaves the capture reviewable: it is neither an acceptance nor a refusal.
        Assert.Equal(EngineState.Committed, engine.State);
        Assert.Null(engine.ArchiveDirectory);

        engine.ConfirmAndExport(QueueDir());

        JsonObject[] chain = Assertions(engine);
        Assert.Equal(new[] { "correct", "confirm" }, chain.Select(item => (string?)item["decision"]).ToArray());

        JsonObject correction = chain[0];
        Assert.Equal("/review/correction", (string?)correction["target"]!["path"]);
        Assert.Equal("the second click was on Cancel, not Save", (string?)correction["value"]);
        Assert.Equal("the second click was on Cancel, not Save", (string?)correction["reason"]);
        Assert.Equal("corrected", (string?)correction["provenance"]!["factClass"]);
        Assert.False(correction.ContainsKey("supersedes"));

        Assert.Equal((string?)correction["assertionId"], (string?)chain[1]["supersedes"]);

        // The corrected observation itself is untouched: an assertion claims a different reading of
        // the evidence, it does not edit the evidence.
        Assert.Equal("declared", (string?)chain[1]["provenance"]!["factClass"]);
        Assert.All(Records(engine), record =>
            Assert.Equal("observed", (string?)record["provenance"]!["factClass"]));
    }

    /// <summary>
    /// Correcting a finalized archive is a new immutable revision with its own identity, not an
    /// assertion — the macOS client forks one, this client does not. Writing the assertion anyway
    /// would publish a claim that a correction happened when nothing downstream can act on it, so the
    /// call is refused and says why.
    /// </summary>
    [Fact]
    public void CorrectingAFinalizedArchiveIsRefusedRatherThanFaked()
    {
        CaptureEngine engine = CaptureEngine.Start(Config());
        engine.Observe(Click(1));
        engine.Stop();
        engine.ConfirmAndExport(QueueDir());

        InvalidOperationException refused = Assert.Throws<InvalidOperationException>(
            () => engine.Correct("the click was on Cancel"));
        Assert.Contains("forking a new revision", refused.Message, StringComparison.Ordinal);

        // Nothing was written: the archive still carries only the confirmation it was sealed with.
        Assert.Equal(new[] { "confirm" }, Assertions(engine).Select(item => (string?)item["decision"]).ToArray());
    }

    [Fact]
    public void ConfirmAndExportTwiceProducesIdenticalContainerBytes()
    {
        CaptureEngine engine = CaptureEngine.Start(Config());
        engine.Observe(Click(1));
        engine.Stop();

        string queue = QueueDir();
        string first = engine.ConfirmAndExport(queue);
        byte[] firstBytes = File.ReadAllBytes(first);
        string second = engine.ConfirmAndExport(queue);

        Assert.Equal(first, second);
        Assert.Equal(firstBytes, File.ReadAllBytes(second));
        Assert.Equal(EngineState.Confirmed, engine.State);
        Assert.EndsWith(".jazz-archive", second, StringComparison.Ordinal);

        // The retry re-exported the sealed archive rather than deciding a second time: the chain
        // records what the reviewer decided, not how many times the hand-off was attempted.
        JsonObject decision = Assert.Single(Assertions(engine));
        Assert.Equal("confirm", (string?)decision["decision"]);
        Assert.False(decision.ContainsKey("reason"));
        Assert.Single(DraftAssertions(engine));
    }

    [Fact]
    public void ObservingAfterStopIsRefused()
    {
        CaptureEngine engine = CaptureEngine.Start(Config());
        engine.Stop();

        Assert.Throws<InvalidOperationException>(() => engine.Observe(Click(1)));
        Assert.Throws<InvalidOperationException>(() => engine.Stop());
    }

    [Fact]
    public void AnAttachedArtifactIsCitedByItsObservationAndCitesItBack()
    {
        CaptureEngine engine = CaptureEngine.Start(Config());
        engine.StartLabel("Enter the supplier invoice");
        string? artifactId = engine.ObserveWithArtifact(Click(1), Attachment());
        engine.EndLabel();
        StopResult stopped = engine.Stop();
        engine.ConfirmAndExport(QueueDir());

        Assert.NotNull(artifactId);
        Assert.StartsWith("art-", artifactId, StringComparison.Ordinal);
        Assert.Equal(1, stopped.ArtifactCount);

        JsonObject artifact = Assert.Single(Artifacts(engine));
        Assert.Equal(artifactId, (string?)artifact["artifactId"]);
        Assert.Equal(engine.Identity.CaptureId, (string?)artifact["captureId"]);
        Assert.Equal(ArtifactKind, (string?)artifact["kind"]);

        JsonObject citing = Assert.Single(
            Records(engine),
            record => ((JsonArray)record["artifactRefs"]!).Count > 0);
        JsonObject reference = Assert.IsType<JsonObject>(Assert.Single((JsonArray)citing["artifactRefs"]!));
        Assert.Equal(artifactId, (string?)reference["artifactId"]);
        Assert.Equal(ArtifactKind, (string?)reference["role"]);

        // Both directions: the record cites the artifact, and the artifact names the observation it
        // belongs to plus the label that was open when the bytes were produced.
        Assert.Equal(
            new[] { (string?)citing["observationId"] },
            ((JsonArray)artifact["observationRefs"]!).Select(node => (string?)node).ToArray());
        Assert.Equal(
            ((JsonArray)citing["labelRefs"]!).Select(node => (string?)node).ToArray(),
            ((JsonArray)artifact["labelRefs"]!).Select(node => (string?)node).ToArray());
        Assert.Single((JsonArray)artifact["labelRefs"]!);
    }

    [Fact]
    public void AnEventTheOwnerGateRefusesIngestsNoBytes()
    {
        CaptureEngine engine = CaptureEngine.Start(Config(SecretApp));

        string? denylisted = engine.ObserveWithArtifact(
            new ClickEvent
            {
                OccurredAt = _clock.Next(),
                Application = new AppIdentity(AppIdentity.AumidNamespace, SecretApp),
            },
            Attachment());
        string? unowned = engine.ObserveWithArtifact(
            new ClickEvent { OccurredAt = _clock.Next() },
            Attachment());

        StopResult stopped = engine.Stop();
        engine.ConfirmAndExport(QueueDir());

        // The refusal is still evidence — both events consumed a stream position and became gaps —
        // but the payload the policy just declined to keep never reached the disk.
        Assert.Null(denylisted);
        Assert.Null(unowned);
        Assert.Equal(0, stopped.ArtifactCount);
        Assert.Equal(2, stopped.GapCount);
        Assert.False(Directory.Exists(Path.Combine(engine.ArchiveDirectory!, "blobs")));
        Assert.False(File.Exists(Path.Combine(SessionDir(engine), ArchiveWriter.ArtifactsFileName)));
    }

    [Fact]
    public void AnApplicationExcludedByItsOtherIdentityBecomesADenylistGap()
    {
        // The click resolved to the vault's executable path; the user excluded the vault by AUMID.
        // Attribution hands the engine the excluded alias, and the existing owner gate does the rest.
        CaptureEngine engine = CaptureEngine.Start(Config(SecretApp));
        var exe = new AppIdentity(AppIdentity.ExecutablePathNamespace, "c:/program files/contoso/vault.exe");
        var aumid = new AppIdentity(AppIdentity.AumidNamespace, SecretApp);
        var denylist = new ApplicationDenylist(engine.CapturePolicy.ExcludedApplications);

        string? recorded = engine.ObserveWithArtifact(
            new ClickEvent
            {
                OccurredAt = _clock.Next(),
                Application = DenylistAttribution.Attribute(exe, new[] { aumid }, denylist),
                TargetRole = "Button",
                TargetAccessibleName = "Reveal password",
            },
            Attachment());
        StopResult stopped = engine.Stop();
        engine.ConfirmAndExport(QueueDir());

        Assert.Null(recorded);
        Assert.Equal(0, stopped.ArtifactCount);
        Assert.Equal(1, stopped.GapCount);
        Assert.DoesNotContain(ActivityPayloads(engine), payload => (string?)payload["eventType"] == "click");
        Assert.False(Directory.Exists(Path.Combine(engine.ArchiveDirectory!, "blobs")));

        JsonObject commit = ReadDocument(Path.Combine(SessionDir(engine), "commit.json"));
        var gap = Assert.IsType<JsonObject>(Assert.Single(Assert.IsType<JsonArray>(commit["gaps"])));
        Assert.Equal(CaptureGapDetails.ApplicationDenylist, (string?)gap["detail"]);
    }

    [Fact]
    public void AnAttachmentTheArchiveCouldNotAcceptIsRefusedBeforeAnythingIsReserved()
    {
        CaptureEngine engine = CaptureEngine.Start(Config());

        Assert.Throws<ArgumentException>(() => engine.ObserveWithArtifact(
            Click(1),
            new ArtifactAttachment("Screenshot", "image/jpeg", Payload)));

        // The rejected call left no reservation behind, so the capture still commits: an argument
        // mistake must not cost the whole recording.
        engine.Observe(Click(1));
        StopResult stopped = engine.Stop();
        Assert.Equal(0, stopped.ArtifactCount);
        Assert.Equal(0, stopped.GapCount);
    }

    [Fact]
    public void ConfirmedArchivePassesTheContractValidator()
    {
        string? uv = FindUv();
        if (uv is null)
        {
            // xUnit 2.5 cannot skip at run time; the outer gate simply cannot run without uv.
            Console.WriteLine(
                "SKIPPED ConfirmedArchivePassesTheContractValidator: uv is not installed, so "
                    + "contract/archive/validate_archives.py cannot be executed.");
            return;
        }

        CaptureEngine engine = Recorded();

        // Reviewed the way a reviewer actually would: a correction first, then the confirmation that
        // supersedes it. Two links rather than one, so the validator has to resolve the chain as well
        // as the individual decisions.
        engine.Correct("the invoice number was misread");
        string zip = engine.ConfirmAndExport(QueueDir());

        Assert.True(File.Exists(zip));

        JsonObject[] labels = Labels(engine);
        Assert.Equal(2, labels.Length);
        Assert.All(labels, label => Assert.Equal("closed", (string?)label["status"]));

        string fixture = Validate(engine, out int exitCode, out string output);

        Assert.True(exitCode == 0, "validate_archives.py failed:\n" + output);
        Assert.Contains("ok    " + FixtureName, output, StringComparison.Ordinal);

        // The fixture the validator just accepted really did carry the labels and a real artifact
        // with its blob, so the pass is evidence about archives that have them rather than about an
        // archive that happened to have none.
        Assert.True(File.Exists(Path.Combine(
            fixture,
            "sessions",
            engine.Identity.SessionId,
            ArchiveWriter.LabelsFileName)));
        Assert.True(File.Exists(Path.Combine(
            fixture,
            "sessions",
            engine.Identity.SessionId,
            ArchiveWriter.ArtifactsFileName)));
        Assert.All(Blobs(fixture), blob => Assert.True(File.Exists(blob)));

        // The same for the review overlay: without this the run would still be green for an archive
        // that recorded no decision at all, which is precisely the state this pipeline exists to end.
        string assertionsPath = Path.Combine(
            fixture,
            "sessions",
            engine.Identity.SessionId,
            ArchiveWriter.AssertionsFileName);
        Assert.True(
            File.Exists(assertionsPath),
            "the archive the validator accepted carries no assertions.ndjson");

        JsonObject[] chain = ReadNdjson(assertionsPath);
        Assert.Equal(new[] { "correct", "confirm" }, chain.Select(item => (string?)item["decision"]).ToArray());

        JsonObject confirmation = chain[^1];
        Assert.Equal(engine.Identity.ArchiveId, (string?)confirmation["target"]!["id"]);
        Assert.Equal(engine.Identity.ActorId, (string?)confirmation["authoredByActorId"]);
        Assert.Equal("archive", (string?)confirmation["scope"]);
        Assert.Equal((string?)chain[0]["assertionId"], (string?)confirmation["supersedes"]);

        // A narration clip is in there too, and the validator resolves references in both
        // directions: the clip names its label, and the label names the clip back. A one-way link
        // would pass a shape check and still leave a reader unable to tell which task was narrated.
        JsonObject[] narration = Artifacts(engine)
            .Where(artifact => (string?)artifact["kind"] == NarrationAudioV1.Kind)
            .ToArray();

        // One clip per label, because the microphone runs inside a label and nowhere else.
        Assert.Equal(labels.Length, narration.Length);
        Assert.All(narration, clip =>
        {
            Assert.Equal(NarrationWave.MediaType, (string?)clip["content"]?["mediaType"]);

            // Both sides are arrays of bare identifiers, not ref objects.
            string narratedLabel = Assert.Single(
                Assert.IsType<JsonArray>(clip["labelRefs"]).Select(id => (string?)id))!;
            JsonObject owner = Assert.Single(
                labels,
                label => (string?)label["labelId"] == narratedLabel);
            Assert.Contains(
                Assert.IsType<JsonArray>(owner["narrationArtifactRefs"]).Select(id => (string?)id),
                artifactId => artifactId == (string?)clip["artifactId"]);
        });

        // And one of those artifacts is a screenshot carrying the whole evidence profile, so the
        // pass covers the conditional rules the validator only reaches once a v1 key is present.
        JsonObject screenshot = Assert.Single(
            Artifacts(engine),
            artifact => (string?)artifact["kind"] == ScreenshotEvidenceV1.Kind);
        var extensions = Assert.IsType<JsonObject>(screenshot["extensions"]);
        Assert.Equal(
            new[]
            {
                ScreenshotEvidenceV1.RequestStartedAtKey,
                ScreenshotEvidenceV1.FrameCompletedAtKey,
                ScreenshotEvidenceV1.MonotonicDurationMillisKey,
                ScreenshotEvidenceV1.ScopeKey,
                ScreenshotEvidenceV1.OwnerBundleIdKey,
                ScreenshotEvidenceV1.WindowIdKey,
            },
            extensions.Select(pair => pair.Key).ToArray());
        Assert.Equal("image/jpeg", (string?)screenshot["content"]!["mediaType"]);
        Assert.Equal("partial", (string?)screenshot["quality"]!["status"]);
        Assert.Equal(ScreenshotDurationMillis, (long?)screenshot["quality"]!["timingErrorMillis"]);

        // The frozen capture policy admits the modality the profile cross-checks against, and the
        // citing observation is partial for the same reason the artifact is.
        JsonObject session = ReadDocument(Path.Combine(
            fixture,
            "sessions",
            engine.Identity.SessionId,
            "session.json"));
        Assert.Contains(
            "screenshots",
            Assert.IsType<JsonArray>(session["capturePolicy"]!["modalities"])
                .Select(node => (string?)node));

        JsonObject citing = Assert.Single(
            Records(engine),
            record => ((JsonArray)record["artifactRefs"]!)
                .Any(node => (string?)node!["role"] == ScreenshotEvidenceV1.Role));
        Assert.Equal("partial", (string?)citing["quality"]!["status"]);
        Assert.Equal(
            new[] { ScreenshotEvidenceV1.TemporalIntervalReason },
            Assert.IsType<JsonArray>(citing["quality"]!["reasons"]).Select(node => (string?)node).ToArray());
    }

    /// <summary>
    /// The other half of the gate. The archive is internally consistent — every digest checks out,
    /// the blob hashes to its own name — and it is still rejected, because the screenshot's declared
    /// interval is one millisecond wider than the monotonic duration it claims to have measured.
    /// That is the whole point of the profile: two producers must not be able to disagree about when
    /// a frame was taken while both look locally well-formed.
    /// </summary>
    [Fact]
    public void TheContractValidatorRejectsAnInconsistentScreenshotProfile()
    {
        string? uv = FindUv();
        if (uv is null)
        {
            Console.WriteLine(
                "SKIPPED TheContractValidatorRejectsAnInconsistentScreenshotProfile: uv is not "
                    + "installed, so contract/archive/validate_archives.py cannot be executed.");
            return;
        }

        CaptureEngine engine = CaptureEngine.Start(Config(screenshots: true));

        // Built by hand rather than through ScreenshotEvidence.Attach, which refuses this: the
        // engine deliberately does not second-guess a host's evidence profile, so a producer that
        // skips the builder can reach the archive with a broken one.
        ScreenshotEvidence sound = Screenshot();
        var broken = new ArtifactAttachment(
            ScreenshotEvidenceV1.Kind,
            ScreenshotEvidenceV1.MediaType,
            ScreenshotBytes.TinyJpeg)
        {
            Role = ScreenshotEvidenceV1.Role,
            SourceRole = ScreenshotEvidenceV1.SourceRole,
            CaptureInterval = sound.CaptureInterval(),
            Quality = new ArtifactQuality(
                ArtifactQualityStatus.Partial,
                new[] { ScreenshotEvidenceV1.TemporalIntervalReason },
                ScreenshotDurationMillis - 1),
            Privacy = ArtifactPrivacy.Captured("consent-v1"),
            Extensions = Extensions(sound, ScreenshotDurationMillis - 1),
        };

        Assert.NotEmpty(ScreenshotEvidenceProfile.Errors(broken, engine.CapturePolicy));

        engine.ObserveWithArtifact(Click(1), broken, broken.Quality);
        engine.Stop();
        engine.ConfirmAndExport(QueueDir());

        (int exitCode, string output) = RunValidator(uv, Stage(engine));

        Assert.True(
            exitCode != 0,
            "validate_archives.py accepted an inconsistent screenshot profile:\n" + output);
        Assert.Contains(
            "screenshot interval differs from its monotonic duration",
            output,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// The narration counterpart. A clip that names a label the archive does not contain is the
    /// failure mode a one-way reference check would miss: the artifact is well-formed, its bytes
    /// hash correctly, and every digest still agrees. Only resolving the reference catches it, and
    /// a reader who cannot resolve it cannot say which task was narrated.
    /// </summary>
    [Fact]
    public void TheContractValidatorRejectsNarrationBoundToAnAbsentLabel()
    {
        string? uv = FindUv();
        if (uv is null)
        {
            Console.WriteLine(
                "SKIPPED TheContractValidatorRejectsNarrationBoundToAnAbsentLabel: uv is not "
                    + "installed, so contract/archive/validate_archives.py cannot be executed.");
            return;
        }

        CaptureEngine engine = Recorded();
        engine.ConfirmAndExport(QueueDir());
        string fixture = Stage(engine);

        // Repoint one clip at a label id that never existed, then reseal every digest around the
        // edit the way a determined producer would, so the reference is the only thing left wrong.
        string labels = Path.Combine(fixture, "sessions", engine.Identity.SessionId, ArchiveWriter.LabelsFileName);
        string artifacts = Path.Combine(fixture, "sessions", engine.Identity.SessionId, ArchiveWriter.ArtifactsFileName);
        string absent = "l-00000000-0000-7000-8000-0000000000ff";

        string[] lines = File.ReadAllLines(artifacts);
        var rewritten = new List<string>(lines.Length);
        var repointed = false;
        foreach (string line in lines)
        {
            JsonObject artifact = (JsonObject)JsonStrictParser.Parse(line)!;
            if (!repointed && (string?)artifact["kind"] == NarrationAudioV1.Kind)
            {
                artifact["labelRefs"] = new JsonArray(absent);
                repointed = true;
            }

            rewritten.Add(artifact.ToJsonString());
        }

        Assert.True(repointed, "the recorded archive carried no narration clip to repoint");
        File.WriteAllText(artifacts, string.Join("\n", rewritten) + "\n", new UTF8Encoding(false));
        ArchiveFixtures.ResealInventoryAndManifest(fixture);

        (int exitCode, string output) = RunValidator(uv, fixture);

        Assert.True(
            exitCode != 0,
            "validate_archives.py accepted a narration clip bound to an absent label:\n" + output);

        // Naming the reason matters: without it this would still pass if the reseal had left some
        // unrelated digest wrong, and the test would prove nothing about reference resolution.
        Assert.Contains("references unknown label", output, StringComparison.Ordinal);
        Assert.True(
            File.Exists(labels),
            "the labels file the clip should have referenced is missing from the fixture");
    }

    /// <summary>
    /// The review overlay's own negative. A decision is only worth as much as the person who took
    /// it, so an assertion authored by an actor the manifest never declared is unattributable: the
    /// archive says a review happened but cannot say whose. Every digest still agrees and the
    /// document still satisfies its schema — only resolving the author against the declared actors
    /// catches it, which is exactly what the writer refuses to publish and the validator refuses to
    /// accept.
    /// </summary>
    [Fact]
    public void TheContractValidatorRejectsAnAssertionAuthoredByAnUndeclaredActor()
    {
        string? uv = FindUv();
        if (uv is null)
        {
            Console.WriteLine(
                "SKIPPED TheContractValidatorRejectsAnAssertionAuthoredByAnUndeclaredActor: uv is "
                    + "not installed, so contract/archive/validate_archives.py cannot be executed.");
            return;
        }

        CaptureEngine engine = CaptureEngine.Start(Config());
        engine.Observe(Click(1));
        engine.Stop();
        engine.ConfirmAndExport(QueueDir());

        string fixture = Stage(engine);
        string assertions = Path.Combine(
            fixture,
            "sessions",
            engine.Identity.SessionId,
            ArchiveWriter.AssertionsFileName);

        // A well-formed actor identifier that this archive simply never declared, then every digest
        // above the edit resealed the way a determined producer would, so the dangling author is the
        // only thing left wrong.
        const string stranger = "actor-00000000-0000-7000-8000-0000000000ff";
        JsonObject confirmation = Assert.Single(ReadNdjson(assertions));
        Assert.NotEqual(stranger, (string?)confirmation["authoredByActorId"]);
        confirmation["authoredByActorId"] = stranger;
        File.WriteAllText(assertions, confirmation.ToJsonString() + "\n", new UTF8Encoding(false));
        ArchiveFixtures.ResealInventoryAndManifest(fixture);

        (int exitCode, string output) = RunValidator(uv, fixture);

        Assert.True(
            exitCode != 0,
            "validate_archives.py accepted an assertion authored by an undeclared actor:\n" + output);
        Assert.Contains("has unknown author", output, StringComparison.Ordinal);
    }

    /// <summary>
    /// Proves the gate above has teeth. The archive is byte-identical to the one the validator just
    /// accepted except for a single flipped bit inside the blob, and that has to be enough: an
    /// artifact whose bytes no longer hash to their own name is exactly the failure the
    /// content-addressed layout exists to catch.
    /// </summary>
    [Fact]
    public void TheContractValidatorRejectsAnArchiveWhoseBlobWasCorrupted()
    {
        string? uv = FindUv();
        if (uv is null)
        {
            Console.WriteLine(
                "SKIPPED TheContractValidatorRejectsAnArchiveWhoseBlobWasCorrupted: uv is not "
                    + "installed, so contract/archive/validate_archives.py cannot be executed.");
            return;
        }

        CaptureEngine engine = Recorded();
        engine.ConfirmAndExport(QueueDir());

        string fixture = Stage(engine);
        string blob = Blobs(fixture)[0];
        byte[] bytes = File.ReadAllBytes(blob);
        bytes[0] ^= 0x01;
        File.WriteAllBytes(blob, bytes);

        (int exitCode, string output) = RunValidator(uv, fixture);

        Assert.True(exitCode != 0, "validate_archives.py accepted a corrupted blob:\n" + output);
        Assert.Contains("content sha256 differs", output, StringComparison.Ordinal);
    }

    /// <summary>
    /// The capture the validator tests run against: a denylisted click, two bracketed segments —
    /// one the user closed by hand, one Stop had to close for them — one observation that produced
    /// neutral bytes, and one click that produced a real screenshot with its whole evidence profile.
    /// </summary>
    /// <summary>
    /// A recorder that seals one clip per label, which is the only shape narration takes: the
    /// microphone runs inside a label and nowhere else.
    /// </summary>
    private FakeNarrationSource Narrator()
    {
        var source = new FakeNarrationSource();
        for (var clip = 0; clip < 2; clip++)
        {
            source.ThenStart(NarrationStartResult.Started)
                .ThenSeal(NarrationSealResult.Sealed(new NarrationClip(
                    _clock.Next().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
                    _clock.Next().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
                    NarrationWave.Wrap(new byte[320]),
                    NarrationWave.MediaType)));
        }

        return source;
    }

    private CaptureEngine Recorded()
    {
        EngineConfig config = Config(screenshots: true, SecretApp) with
        {
            NarrationEnabled = true,
            NarrationSource = Narrator(),
        };
        CaptureEngine engine = CaptureEngine.Start(config);
        engine.Observe(Click(1));
        engine.Observe(Click(2));
        engine.Observe(new ClickEvent
        {
            OccurredAt = _clock.Next(),
            Application = new AppIdentity(AppIdentity.AumidNamespace, SecretApp),
        });

        engine.StartLabel("Enter the supplier invoice");
        engine.Observe(new InputEvent
        {
            OccurredAt = _clock.Next(),
            Application = new AppIdentity(AppIdentity.AumidNamespace, Editor),
            RawText = "invoice for john@doe.com",
            TargetRole = "Edit",
            TargetAccessibleName = "To",
        });
        engine.ObserveWithArtifact(Click(1), Attachment());

        ScreenshotEvidence screenshot = Screenshot();
        ArtifactAttachment frame = screenshot.Attach(ScreenshotBytes.TinyJpeg, engine.CapturePolicy);
        engine.ObserveWithArtifact(Click(1), frame, frame.Quality);

        engine.EndLabel();
        engine.StartLabel("Check it against the purchase order");
        engine.Observe(new NavigateEvent
        {
            OccurredAt = _clock.Next(),
            Application = new AppIdentity(AppIdentity.AumidNamespace, Browser, "Contoso Browser", "3.2.1"),
            System = "Contoso Browser",
        });
        engine.Stop();
        return engine;
    }

    /// <summary>
    /// Copies the contract tree into a scratch root and adds the finalized archive as one more
    /// fixture. validate_archives.py takes no arguments: it validates every directory inside the
    /// fixtures directory next to itself.
    /// </summary>
    private string Stage(CaptureEngine engine)
    {
        string contractCopy = Path.Combine(_root, "validator", "contract");
        if (!Directory.Exists(contractCopy))
        {
            CopyDirectory(Path.Combine(ContractPaths.Root(), "contract"), contractCopy);
        }

        string fixture = Path.Combine(contractCopy, "archive", "fixtures", FixtureName);
        CopyDirectory(engine.ArchiveDirectory!, fixture);
        return fixture;
    }

    private string Validate(CaptureEngine engine, out int exitCode, out string output)
    {
        string fixture = Stage(engine);
        (exitCode, output) = RunValidator(FindUv()!, fixture);
        return fixture;
    }

    private (int ExitCode, string Output) RunValidator(string uv, string fixture)
    {
        string harness = Path.Combine(_root, "validator");
        return Run(
            uv,
            new[] { "run", "--script", Path.Combine(harness, "contract", "archive", "validate_archives.py") },
            harness);
    }

    /// <summary>Every blob of the archive at <paramref name="archiveDir"/>, in a stable order.</summary>
    private static string[] Blobs(string archiveDir) =>
        Directory.GetFiles(Path.Combine(archiveDir, "blobs"), "*", SearchOption.AllDirectories)
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();

    /// <summary>
    /// A neutral payload, proving the artifact pipeline works for a kind that drags in no evidence
    /// profile of its own.
    /// </summary>
    private static ArtifactAttachment Attachment() => new(ArtifactKind, "application/octet-stream", Payload);

    /// <summary>One window-scope screenshot's acquisition evidence, at a fixed point in the capture.</summary>
    private static ScreenshotEvidence Screenshot() => ScreenshotEvidence.FromMonotonicDuration(
        new DateTimeOffset(2026, 7, 22, 8, 0, 10, TimeSpan.Zero),
        ScreenshotDurationMillis,
        new ScreenshotWindowScope(Editor, 4242));

    /// <summary>
    /// The evidence's extensions with a caller-chosen duration, so a test can write one that
    /// disagrees with the interval it sits next to.
    /// </summary>
    private static JsonObject Extensions(ScreenshotEvidence evidence, long durationMillis)
    {
        JsonObject extensions = evidence.Extensions();
        extensions[ScreenshotEvidenceV1.MonotonicDurationMillisKey] = durationMillis;
        return extensions;
    }

    private EngineConfig Config(params string[] excludedApplications) =>
        Config(screenshots: false, excludedApplications);

    private EngineConfig Config(bool screenshots, params string[] excludedApplications) => new(
        _root,
        "petr",
        "WIN-DEV-01",
        "1.0.0",
        excludedApplications,
        ScreenshotsEnabled: screenshots,
        _clock.Next);

    private ClickEvent Click(int clickCount) => new()
    {
        OccurredAt = _clock.Next(),
        Application = new AppIdentity(AppIdentity.AumidNamespace, Editor, "Contoso Editor", "2.0"),
        System = "Contoso Editor",
        TargetRole = "Button",
        TargetAccessibleName = "Save",
        TargetBoundingBox = new BoundingBox(4, 8, 60, 20),
        ClickCount = clickCount,
    };

    private string QueueDir() => Path.Combine(_root, "queue");

    private static string SessionDir(CaptureEngine engine) =>
        Path.Combine(engine.ArchiveDirectory!, "sessions", engine.Identity.SessionId);

    private static IReadOnlyList<JsonObject> Records(CaptureEngine engine) =>
        File.ReadAllLines(Path.Combine(SessionDir(engine), ArchiveWriter.RecordsFileName))
            .Where(line => line.Length > 0)
            .Select(line => (JsonObject)JsonStrictParser.Parse(line)!)
            .ToArray();

    private static JsonObject[] ActivityPayloads(CaptureEngine engine) => Records(engine)
        .Where(record => (string?)record["recordType"] == ArchiveContracts.ActivityEventRecordType)
        .Select(record => (JsonObject)record["payload"]!)
        .ToArray();

    private static JsonObject[] Artifacts(CaptureEngine engine) =>
        File.ReadAllLines(Path.Combine(SessionDir(engine), ArchiveWriter.ArtifactsFileName))
            .Where(line => line.Length > 0)
            .Select(line => (JsonObject)JsonStrictParser.Parse(line)!)
            .ToArray();

    private static JsonObject[] Labels(CaptureEngine engine) =>
        File.ReadAllLines(Path.Combine(SessionDir(engine), ArchiveWriter.LabelsFileName))
            .Where(line => line.Length > 0)
            .Select(line => (JsonObject)JsonStrictParser.Parse(line)!)
            .ToArray();

    /// <summary>The review overlay sealed inside the finalized archive, in decision order.</summary>
    private static JsonObject[] Assertions(CaptureEngine engine) =>
        ReadNdjson(Path.Combine(SessionDir(engine), ArchiveWriter.AssertionsFileName));

    /// <summary>The review overlay beside the draft, which a refused capture never outgrows.</summary>
    private JsonObject[] DraftAssertions(CaptureEngine engine) => ReadNdjson(Path.Combine(
        _root,
        CaptureJournal.StateRootName,
        engine.Identity.ArchiveId,
        ArchiveReviewLog.FileName));

    private static JsonObject[] ReadNdjson(string path) => File.ReadAllLines(path)
        .Where(line => line.Length > 0)
        .Select(line => (JsonObject)JsonStrictParser.Parse(line)!)
        .ToArray();

    /// <summary>The record an interval endpoint names, or a failure naming the dangling reference.</summary>
    private static JsonObject Endpoint(IReadOnlyList<JsonObject> records, string? observationId)
    {
        Assert.NotNull(observationId);
        return Assert.Single(records, record => (string?)record["observationId"] == observationId);
    }

    private static JsonObject ReadDocument(string path) =>
        (JsonObject)JsonStrictParser.Parse(File.ReadAllText(path, Encoding.UTF8))!;

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (string directory in Directory.GetDirectories(source))
        {
            CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
        }

        foreach (string file in Directory.GetFiles(source))
        {
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        }
    }

    private static string? FindUv()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (string candidate in new[]
                 {
                     "/opt/homebrew/bin/uv",
                     "/usr/local/bin/uv",
                     Path.Combine(home, ".local", "bin", "uv"),
                     Path.Combine(home, ".cargo", "bin", "uv"),
                 })
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static (int ExitCode, string Output) Run(string fileName, string[] arguments, string workingDirectory)
    {
        Directory.CreateDirectory(workingDirectory);
        var info = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (string argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        using var process = Process.Start(info)
            ?? throw new InvalidOperationException("could not start " + fileName);
        string standardOutput = process.StandardOutput.ReadToEnd();
        string standardError = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, standardOutput + standardError);
    }

    /// <summary>A monotonic injected clock: every read advances the capture by one second.</summary>
    private sealed class TestClock
    {
        private DateTimeOffset _now = new(2026, 7, 22, 8, 0, 0, TimeSpan.Zero);

        public DateTimeOffset Next()
        {
            DateTimeOffset value = _now;
            _now = _now.AddSeconds(1);
            return value;
        }
    }
}
