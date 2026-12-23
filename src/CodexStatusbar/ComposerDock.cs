using System.Windows.Automation;

namespace CodexStatusbar;

/// <summary>Which element the strip is currently docked against.</summary>
internal enum ComposerReferenceSource
{
    /// <summary>No usable reference; the strip cannot be docked.</summary>
    None = 0,

    /// <summary>The official Context-usage indicator itself. The preferred source.</summary>
    UiaContext = 1,

    /// <summary>The model selector: its left edge stands in for the Context indicator's.</summary>
    UiaModel = 2,

    /// <summary>The composer card: the toolbar row is derived from its bottom-right corner.</summary>
    UiaComposer = 3,

    /// <summary>Nothing but the Codex window rectangle: fixed DIP offsets from its bottom-right.</summary>
    Window = 4
}

/// <summary>
/// One measurement of the Codex composer toolbar, in physical screen pixels.
///
/// <para>Every rectangle here was read from the real UI Automation tree of the running Codex
/// Desktop window, not inferred from a window-size percentage. <see cref="ReferenceRect"/> is the
/// element the strip's right edge is placed against; <see cref="RowRect"/> is the toolbar row's own
/// box, used for vertical alignment, because the Context icon is not centred in its row (its CSS
/// <c>vertical-align: middle</c> sits it ~2.5 px low at 150%) and aligning to it would put the text
/// baseline below the model selector's.</para>
/// </summary>
internal sealed record ComposerDockSnapshot(
    ComposerReferenceSource Source,
    IntRect ReferenceRect,
    IntRect RowRect,
    IntRect ComposerRect,
    IntRect LeftClusterRect,
    string ElementName,
    string AutomationId,
    string ControlType,
    string ClassName,
    long WindowHandle,
    int ElementIndex,
    string? Failure)
{
    public static readonly ComposerDockSnapshot Empty = new(
        ComposerReferenceSource.None,
        default,
        default,
        default,
        default,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        0,
        -1,
        null);

    public bool IsOffscreen { get; init; }

    /// <summary>Only the actual Context indicator may enable the overlay.</summary>
    public bool HasReference =>
        Source == ComposerReferenceSource.UiaContext && !IsOffscreen && IsContextIcon(ElementName, ClassName)
        && !ReferenceRect.IsEmpty && HasRow && ReferenceRect.Height <= RowRect.Height
        && ReferenceRect.Top < RowRect.Bottom && ReferenceRect.Bottom > RowRect.Top;

    internal static bool IsContextIcon(string name, string className)
    {
        if (name.StartsWith("上下文用量", StringComparison.Ordinal)
            || name.StartsWith("Context usage", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Context window", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Other locales can still identify the icon by its percentage and both design
        // tokens. Neither a generic description class nor an arbitrary Image is enough.
        if (!name.Contains('%') || !name.Any(char.IsDigit))
        {
            return false;
        }

        var classes = className.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return classes.Contains("icon-xs") && classes.Contains("text-codex-description");
    }

    /// <summary>True when the toolbar row's own box is known, which is what vertical alignment uses.</summary>
    public bool HasRow => !RowRect.IsEmpty;

    /// <summary>The row's vertical centre: the row box when known, otherwise the reference box.</summary>
    public int RowCenterY => HasRow ? RowRect.Y + (RowRect.Height / 2) : ReferenceRect.Y + (ReferenceRect.Height / 2);

    public string DescribeSource() => Source switch
    {
        ComposerReferenceSource.UiaContext => "uia-context",
        ComposerReferenceSource.UiaModel => "uia-model",
        ComposerReferenceSource.UiaComposer => "uia-composer",
        ComposerReferenceSource.Window => "window-fallback",
        _ => "none"
    };
}

/// <summary>
/// Finds and tracks the official Codex composer toolbar through UI Automation.
///
/// <para>Only a visible Context indicator is a valid anchor. Other controls are used to
/// measure the surrounding toolbar, never as evidence that a chat is open.</para>
///
/// <para>The tray process only exchanges immutable snapshots with a disposable helper.
/// A stalled UIA provider cannot block rendering or the independent session monitor.</para>
///
/// <para><b>Read-only.</b> Nothing here invokes a pattern, sets a value, or sends input. The only
/// operations are tree walks and property reads.</para>
/// </summary>
internal sealed class ComposerDockTracker : IDisposable
{
    /// <summary>ClassName Chromium gives the composer's contenteditable host.</summary>
    private const string ComposerEditorClass = "ProseMirror";

    // Focus adds a separate ProseMirror-focused token. A substring match would also
    // select descendants such as ProseMirror-trailingBreak.
    internal static bool IsComposerEditor(string className) =>
        className.Contains(ComposerEditorClass, StringComparison.Ordinal)
        && className.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Contains(ComposerEditorClass, StringComparer.Ordinal);

    /// <summary>
    /// How often the fast path (re-reading the held element) runs when nothing is moving. This is the
    /// accurate path's own cadence and is unchanged from the original design.
    /// </summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>The fastest the fast path may be asked to run, in milliseconds.</summary>
    private const int MinimumPollIntervalMs = 16;

    /// <summary>The slowest it may be asked to run. A request can never make this thread lazier than idle.</summary>
    private const int MaximumPollIntervalMs = (int)250;

    // Window changes, moves, resizes and stale references still request immediate discovery.
    private static readonly TimeSpan ResyncInterval = TimeSpan.FromMinutes(2);
    private const int ThreadDiscoveryPasses = 3;

    private readonly object _gate = new();
    private readonly Func<IntPtr> _windowProvider;
    private Thread? _thread;
    private CancellationTokenSource? _cancellation;
    private volatile ComposerDockSnapshot _latest = ComposerDockSnapshot.Empty;
    private string? _threadId;
    private volatile int _generation;
    private volatile bool _enabled = true;
    private long _walkCount;
    private long _fastReadCount;
    private long _lastWalkMilliseconds;
    private long _revision;
    private long _resyncRequestCount;
    private long _lastReadTicks;

    /// <summary>
    /// Requested interval for the cheap re-read, in milliseconds. The position fast path raises this
    /// during a drag or a resize so the calibration keeps up with the motion; it is lowered again when
    /// the burst ends, so an idle machine polls exactly as often as it always did.
    ///
    /// <para>Note what this does <b>not</b> change: a full tree walk still happens only when the
    /// reference rectangle moves, when the reference is lost, or on the low-rate safety resync. The burst
    /// raises the rate of reference checks, never the rate of a traversal.</para>
    /// </summary>
    private volatile int _pollIntervalMs = (int)PollInterval.TotalMilliseconds;

    /// <summary>
    /// Whether the cheap re-read path is currently usable, i.e. the loop is holding a Context element it
    /// can re-check without a tree traversal.
    ///
    /// <para>This is deliberately a <b>live</b> flag rather than a reading of the last published snapshot:
    /// the snapshot can still say <c>uia-context</c> for a frame or two after the element has gone, and a
    /// caller that used it to decide "the accurate path is cheap right now" would speed up a loop that is
    /// about to fall back to walking the whole tree on every poll. That is not hypothetical — it turned
    /// one drag into 8 traversals per burst before this flag existed.</para>
    /// </summary>
    private volatile bool _hasCheapPath;

    /// <summary>
    /// Set by <see cref="RequestResync"/>, consumed by the loop. A plain int driven through
    /// <c>Interlocked</c>: the interlocked exchange is the barrier, so marking it volatile as well would
    /// only make the <c>ref</c> argument stop being volatile (and warn about it).
    /// </summary>
    private int _resyncRequested;

    /// <summary>
    /// Whether a moving reference rectangle should trigger a full tree walk.
    ///
    /// <para>True is the original behaviour and stays true whenever the host is at rest: a reference that
    /// moved means the composer re-laid-out, and only a traversal can re-read its siblings. The position
    /// fast path turns it off while a burst is in flight, because during motion the reference moves on
    /// every read and each one would become a traversal — 25 per second during a resize. The motion is
    /// answered geometrically instead, and one forced <see cref="RequestResync"/> when it ends confirms
    /// the settled layout.</para>
    /// </summary>
    public bool WalkOnReferenceMove { get; set; } = true;

    public ComposerDockTracker(Func<IntPtr> windowProvider)
    {
        _windowProvider = windowProvider ?? throw new ArgumentNullException(nameof(windowProvider));
    }

    public ComposerDockSnapshot Latest => _latest;

    public bool HasVisibleContext(long window)
    {
        var snapshot = Latest;
        // Never leave an old strip up if the host stops answering UIA calls.
        return snapshot.WindowHandle == window && snapshot.HasReference
            && MillisecondsSinceLastRead is >= 0 and < 1200;
    }

    // A thread switch can replace the whole composer without changing the HWND. Invalidate
    // synchronously; a UIA call already running for the previous thread must not publish later.
    internal int Generation => _generation;

    public bool ObserveThread(string? threadId)
    {
        lock (_gate)
        {
            if (string.Equals(_threadId, threadId, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var firstObservation = _threadId is null && _generation == 0;
            _threadId = threadId;
            if (firstObservation)
            {
                return false;
            }

            _generation++;
            _latest = ComposerDockSnapshot.Empty;
            _hasCheapPath = false;
            Interlocked.Increment(ref _revision);
            Monitor.PulseAll(_gate);
            return true;
        }
    }

    internal static bool NeedsDiscovery(bool hasContext, TimeSpan sinceWalk) =>
        sinceWalk >= (hasContext ? ResyncInterval : TimeSpan.FromSeconds(1));

    public bool Enabled
    {
        get => _enabled;
        set => _enabled = value;
    }

    public long WalkCount => Interlocked.Read(ref _walkCount);

    public long FastReadCount => Interlocked.Read(ref _fastReadCount);

    public long LastWalkMilliseconds => Interlocked.Read(ref _lastWalkMilliseconds);

    /// <summary>Increments on every published snapshot change, so the owner can tell stale from fresh.</summary>
    public long Revision => Interlocked.Read(ref _revision);

    public long ResyncRequestCount => Interlocked.Read(ref _resyncRequestCount);

    /// <summary>True while the accurate path can re-read its held element instead of walking the tree.</summary>
    public bool HasCheapPath => _hasCheapPath;

    /// <summary>
    /// Milliseconds since the accurate path last took a measurement — a cheap rectangle re-read or a
    /// full walk. This is the age of the numbers the placement is using, which is what the position
    /// diagnostics need; the age of the last *change* would be misleading, because a stable window
    /// stops changing while it is still being measured.
    /// </summary>
    public double MillisecondsSinceLastRead
    {
        get
        {
            var ticks = Interlocked.Read(ref _lastReadTicks);
            return ticks == 0 ? -1 : Environment.TickCount64 - ticks;
        }
    }

    /// <summary>
    /// Accurate-path cadence, in milliseconds. Clamped: a caller may ask for a faster re-read, never
    /// for a slower one than the idle default, and never for a busy loop.
    /// </summary>
    public int AccurateRefreshIntervalMs
    {
        get => _pollIntervalMs;
        set => _pollIntervalMs = Math.Clamp(value, MinimumPollIntervalMs, MaximumPollIntervalMs);
    }

    /// <summary>
    /// Asks for one full discovery pass on the next iteration. Used at the end of a move/resize burst:
    /// the cheap re-read keeps the reference rectangle honest during the motion, but only a traversal
    /// can confirm that the composer's *siblings* (the left cluster, the row) settled back where the
    /// layout thinks they are.
    /// </summary>
    public void RequestResync()
    {
        Interlocked.Increment(ref _resyncRequestCount);
        Interlocked.Exchange(ref _resyncRequested, 1);
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_thread is not null)
            {
                return;
            }

            _cancellation = new CancellationTokenSource();
            var token = _cancellation.Token;
            _thread = new Thread(() => Run(token))
            {
                IsBackground = true,
                Name = "CodexStatusbar.ComposerDock"
            };
            _thread.SetApartmentState(ApartmentState.MTA);
            _thread.Start();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _cancellation?.Cancel();
            Monitor.PulseAll(_gate);
        }
    }

    private void Run(CancellationToken token)
    {
        using var worker = new DockWorkerClient();
        long lastActive = 0;
        bool inactive = true;
        int failures = 0;
        int previousGeneration = Generation;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var generation = Generation;
                var window = _enabled ? _windowProvider().ToInt64() : 0;
                if (window == 0)
                {
                    _hasCheapPath = false;
                    inactive = true;
                    Publish(ComposerDockSnapshot.Empty, generation);
                    if (!_enabled || Environment.TickCount64 - lastActive >= 5000) worker.Stop();
                    Sleep(token, generation);
                    continue;
                }

                try
                {
                    lastActive = Environment.TickCount64;
                    var resync = Interlocked.Exchange(ref _resyncRequested, 0) != 0;
                    var request = new DockRequest(window, generation, resync || inactive, WalkOnReferenceMove);
                    var reply = worker.Read(request, token);
                    failures = 0;
                    inactive = false;

                    // A switch on the same HWND can leave the departing editor visible for one pass.
                    if (generation != previousGeneration)
                    {
                        previousGeneration = generation;
                    }
                    else if (_enabled && _windowProvider().ToInt64() == window)
                    {
                        Accept(reply, generation);
                    }
                    else
                    {
                        inactive = true;
                        _hasCheapPath = false;
                        Publish(ComposerDockSnapshot.Empty, generation);
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (Exception error) when (error is IOException or InvalidOperationException or TimeoutException
                    or System.ComponentModel.Win32Exception or System.Text.Json.JsonException or InvalidDataException)
                {
                    _hasCheapPath = false;
                    Publish(ComposerDockSnapshot.Empty with { Failure = error.GetType().Name }, generation);
                    worker.Stop();
                    inactive = true;
                    failures = Math.Min(failures + 1, 5);
                }

                Sleep(token, generation, failures == 0 ? 0 : Math.Min(5000, 250 << failures));
            }
        }
        finally
        {
            lock (_gate)
            {
                _thread = null;
                _cancellation?.Dispose();
                _cancellation = null;
            }
        }
    }

    internal void Accept(DockReply reply, int generation)
    {
        lock (_gate)
        {
            if (generation != _generation) return;
            if (reply.Walked)
            {
                Interlocked.Increment(ref _walkCount);
                Interlocked.Exchange(ref _lastWalkMilliseconds, reply.WalkMs);
            }
            if (reply.FastRead) Interlocked.Increment(ref _fastReadCount);
            if (reply.Walked || reply.FastRead)
                Interlocked.Exchange(ref _lastReadTicks, Environment.TickCount64);
            _hasCheapPath = reply.Snapshot.HasReference;
            Publish(reply.Snapshot, generation);
        }
    }

    private void Sleep(CancellationToken token, int generation, int delayMs = 0)
    {
        lock (_gate)
        {
            if (!token.IsCancellationRequested && generation == _generation)
            {
                Monitor.Wait(_gate, delayMs > 0 ? delayMs : _pollIntervalMs);
            }
        }
    }

    internal void Publish(ComposerDockSnapshot snapshot, int generation)
    {
        lock (_gate)
        {
            if (generation != _generation || snapshot == _latest)
            {
                return;
            }

            _latest = snapshot;
            Interlocked.Increment(ref _revision);
        }
    }

    // Only instantiated inside the helper. Never pass AutomationElements over the pipe.
    internal sealed class Reader
    {
        private AutomationElement? _composer;
        private AutomationElement? _reference;
        private AutomationElement? _model;
        private ComposerDockSnapshot _snapshot = ComposerDockSnapshot.Empty;
        private long _window;
        private int _generation;
        private int _walksRemaining;
        private int _freshPasses;
        private long _lastWalk;
        private long _nextFallback;

        internal DockReply Read(DockRequest request)
        {
            if (request.Window == 0) return new(ComposerDockSnapshot.Empty, false, false, 0);
            var now = Environment.TickCount64;
            var changed = request.Window != _window || request.Generation != _generation;
            if (changed || request.Resync)
            {
                if (request.Generation != _generation) _freshPasses = ThreadDiscoveryPasses;
                _walksRemaining = Math.Max(_freshPasses, 2);
                _generation = request.Generation;
                _window = request.Window;
                _nextFallback = 0;
                ForgetElements();
            }

            var quick = false;
            if (_reference is not null)
            {
                if (TryReadRect(_reference, out var rect) && !_reference.Current.IsOffscreen
                    && ComposerDockSnapshot.IsContextIcon(_reference.Current.Name ?? string.Empty, _snapshot.ClassName))
                {
                    quick = true;
                    if (request.WalkOnMove && rect != _snapshot.ReferenceRect) _walksRemaining = 2;
                    _snapshot = _snapshot with { ReferenceRect = rect };
                }
                else
                {
                    ForgetElements();
                    _walksRemaining = 2;
                }
            }

            if (_walksRemaining == 0 && NeedsDiscovery(quick, TimeSpan.FromMilliseconds(now - _lastWalk)))
            {
                _walksRemaining = 1;
                _composer = null;
            }
            if (_walksRemaining == 0) return new(_snapshot, false, quick, 0);

            // On a thread change, re-acquire from the window while the old editor is being replaced.
            if (_freshPasses > 0)
            {
                _composer = null;
                _freshPasses--;
            }
            var started = Environment.TickCount64;
            _snapshot = Walk(new IntPtr(_window), ref _composer, ref _reference, ref _model, ref _nextFallback);
            _lastWalk = Environment.TickCount64;
            _walksRemaining--;
            if (!_snapshot.HasReference) _reference = null;
            return new(_snapshot, true, quick, _lastWalk - started);
        }

        private void ForgetElements()
        {
            _composer = _reference = _model = null;
            _snapshot = ComposerDockSnapshot.Empty;
        }
    }

    // ------------------------------------------------------------------ the walk

    /// <summary>
    /// One full discovery pass. Returns the best snapshot the ladder can produce, holding on to the
    /// AutomationElements so the next iterations can use the cheap fast path.
    /// </summary>
    private static ComposerDockSnapshot Walk(
        IntPtr hwnd,
        ref AutomationElement? composer,
        ref AutomationElement? reference,
        ref AutomationElement? model,
        ref long nextFallback)
    {
        var root = AutomationElement.FromHandle(hwnd);
        if (root is null)
        {
            composer = null;
            reference = null;
            model = null;
            return ComposerDockSnapshot.Empty with { WindowHandle = hwnd.ToInt64(), Failure = "no-root" };
        }

        var walker = TreeWalker.ControlViewWalker;

        // Re-acquire the composer when the held node died.
        if (composer is not null && !TryReadRect(composer, out _))
        {
            composer = null;
        }

        composer ??= FindComposer(root, walker, ref nextFallback);
        if (composer is null)
        {
            reference = null;
            model = null;
            return ComposerDockSnapshot.Empty with
            {
                Source = ComposerReferenceSource.Window,
                WindowHandle = hwnd.ToInt64(),
                Failure = "no-composer"
            };
        }

        if (!TryReadRect(composer, out var composerRect))
        {
            composer = null;
            reference = null;
            model = null;
            return ComposerDockSnapshot.Empty with { WindowHandle = hwnd.ToInt64(), Failure = "composer-stale" };
        }

        // Enumerate the composer's direct children once: the Context indicator, the model selector
        // and the left control cluster are all read out of this single list.
        var children = new List<ChildInfo>(16);
        var childElement = TryFirstChild(walker, composer);
        var index = 0;
        while (childElement is not null && index < 64)
        {
            if (TryReadRect(childElement, out var rect)
                && TryReadProperties(
                    childElement,
                    out var childControlType,
                    out var childName,
                    out var childAutomationId,
                    out var childClassName))
            {
                children.Add(new ChildInfo(
                    childElement,
                    index,
                    rect,
                    childControlType,
                    childName,
                    childAutomationId,
                    childClassName));
            }

            childElement = TryNextSibling(walker, childElement);
            index++;
        }

        var contextIndex = -1;
        AutomationElement? contextElement = null;
        // A thumbnail can be the only Image while the toolbar is being replaced.
        // A generic description class also occurs on unrelated pages.
        for (var i = 0; i < children.Count; i++)
        {
            var candidate = children[i];
            if (candidate.ControlType != "Image")
            {
                continue;
            }

            if (ComposerDockSnapshot.IsContextIcon(candidate.Name, candidate.ClassName))
            {
                contextIndex = i;
                contextElement = candidate.Element;
                break;
            }
        }

        var contextRect = default(IntRect);
        if (contextElement is not null && !TryReadRect(contextElement, out contextRect))
        {
            contextElement = null;
            contextIndex = -1;
            contextRect = default;
        }

        reference = contextElement;

        // Model selector: a Button (possibly one level down inside a display:contents group) that
        // exposes ExpandCollapse — i.e. it opens a menu — lying to the right of the Context icon.
        model = null;
        var modelRect = default(IntRect);
        var modelFound = false;
        foreach (var candidate in children)
        {
            if (!TryExpandableButton(candidate.Element, walker, out var button, out var buttonRect))
            {
                continue;
            }

            if (!contextRect.IsEmpty && buttonRect.Left < contextRect.Left)
            {
                continue;   // the permission button, which also expands
            }

            if (!modelFound || buttonRect.Left < modelRect.Left)
            {
                model = button;
                modelRect = buttonRect;
                modelFound = true;
            }
        }

        if (model is not null && !TryReadRect(model, out modelRect))
        {
            model = null;
            modelFound = false;
        }

        // Left cluster: the rightmost toolbar-row control that sits left of the Context indicator.
        var leftClusterRight = 0;
        var rowTop = contextRect.IsEmpty ? modelRect.Y : contextRect.Y;
        var rowBottom = contextRect.IsEmpty ? modelRect.Bottom : contextRect.Bottom;
        if (!modelRect.IsEmpty)
        {
            rowTop = Math.Min(rowTop, modelRect.Y);
            rowBottom = Math.Max(rowBottom, modelRect.Bottom);
        }

        foreach (var candidate in children)
        {
            if (contextIndex >= 0 && candidate.Index >= contextIndex)
            {
                continue;
            }

            if (candidate.Rect.IsEmpty || candidate.Rect.Height <= 1)
            {
                continue;   // the editor itself spans the whole card
            }

            // Only real controls count as the barrier. The composer's `display: contents` wrappers have
            // no layout box, so Chromium synthesises a rectangle for them that is wider than any of
            // their children — counting one would shrink the width budget by a hundred pixels or more
            // and hide a strip that had room all along.
            if (candidate.ControlType is not ("Button" or "Image"))
            {
                continue;
            }

            var overlapsRow = candidate.Rect.Bottom > rowTop && candidate.Rect.Y < rowBottom;
            if (!overlapsRow)
            {
                continue;
            }

            leftClusterRight = Math.Max(leftClusterRight, candidate.Rect.Right);
        }

        var source = ComposerReferenceSource.None;
        var referenceRect = default(IntRect);
        var elementName = string.Empty;
        var elementAutomationId = string.Empty;
        var elementControlType = string.Empty;
        var elementClassName = string.Empty;

        if (!contextRect.IsEmpty)
        {
            source = ComposerReferenceSource.UiaContext;
            referenceRect = contextRect;
            if (contextIndex >= 0)
            {
                elementName = children[contextIndex].Name;
                elementAutomationId = children[contextIndex].AutomationId;
                elementControlType = children[contextIndex].ControlType;
                elementClassName = children[contextIndex].ClassName;
            }
        }
        else if (!modelRect.IsEmpty)
        {
            // Level 2: the model selector's left edge, minus the measured distance from the Context
            // indicator's left edge to it. The layout adds that reservation back.
            source = ComposerReferenceSource.UiaModel;
            referenceRect = modelRect;
        }
        else
        {
            // Level 3: the composer card itself; the toolbar row is derived from its bottom edge.
            source = ComposerReferenceSource.UiaComposer;
            referenceRect = composerRect;
        }

        return new ComposerDockSnapshot(
            source,
            referenceRect,
            modelRect.IsEmpty ? contextRect : modelRect,
            composerRect,
            // The left cluster is recorded as a rectangle spanning from the card's left edge to the
            // right edge of its last toolbar-row control. Its `.Right` is what the responsive policy
            // treats as the barrier the strip must not cross.
            leftClusterRight > composerRect.Left
                ? new IntRect(
                    composerRect.Left,
                    rowTop,
                    leftClusterRight - composerRect.Left,
                    Math.Max(1, rowBottom - rowTop))
                : default,
            elementName,
            elementAutomationId,
            elementControlType,
            elementClassName,
            hwnd.ToInt64(),
            contextIndex,
            null)
        {
            IsOffscreen = contextElement is null || contextElement.Current.IsOffscreen
        };
    }

    private static readonly Lazy<Condition> EditorCondition = new(() => new OrCondition(
        new PropertyCondition(AutomationElement.ClassNameProperty, ComposerEditorClass),
        new PropertyCondition(AutomationElement.ClassNameProperty, "ProseMirror ProseMirror-focused")));

    private readonly record struct ChildInfo(
        AutomationElement Element,
        int Index,
        IntRect Rect,
        string ControlType,
        string Name,
        string AutomationId,
        string ClassName);

    /// <summary>
    /// The composer card: the ControlView parent of the ProseMirror contenteditable. The card has no
    /// AutomationId and no stable class of its own, but its editor does, and the relationship is
    /// structural rather than textual.
    /// </summary>
    private static AutomationElement? FindComposer(AutomationElement root, TreeWalker walker, ref long nextFallback)
    {
        // Let the provider find the common classes in one operation. Only use the bounded
        // compatibility walk for class tokens in a different order or with extra classes.
        var editor = root.FindFirst(TreeScope.Descendants, EditorCondition.Value);
        if (editor is not null && TryParent(walker, editor) is { } parent) return parent;

        var now = Environment.TickCount64;
        if (now < nextFallback) return null;
        nextFallback = now + 10_000;
        var stack = new Stack<(AutomationElement Element, int Depth)>();
        stack.Push((root, 0));
        var visited = 0;
        while (stack.Count > 0 && visited < 4000)
        {
            var (element, depth) = stack.Pop();
            if (depth > 30)
            {
                continue;
            }

            var child = TryFirstChild(walker, element);
            while (child is not null)
            {
                visited++;
                // Only the class is needed here. Do not read every message's text, id and
                // control type on each search through a long conversation.
                if (IsComposerEditor(child.Current.ClassName ?? string.Empty))
                {
                    return TryParent(walker, child);
                }

                stack.Push((child, depth + 1));
                child = TryNextSibling(walker, child);
            }
        }

        return null;
    }

    /// <summary>
    /// A menu-opening button inside a composer child. The model selector's AutomationId is a
    /// Radix-generated <c>radix-_r_NN_</c> that changes between renders, and its Name contains the
    /// model name, which changes when the user switches models — so neither is used. The
    /// ExpandCollapse pattern plus the geometry is the stable signal.
    /// </summary>
    private static bool TryExpandableButton(
        AutomationElement element,
        TreeWalker walker,
        out AutomationElement button,
        out IntRect rect)
    {
        button = element;
        rect = default;
        var type = TryControlType(element);
        if (type == "Button" && IsExpandable(element) && TryReadRect(element, out rect))
        {
            return true;
        }

        // One level down: the selector lives inside a `display: contents` group.
        var child = TryFirstChild(walker, element);
        var guard = 0;
        while (child is not null && guard < 8)
        {
            if (string.Equals(TryControlType(child), "Button", StringComparison.Ordinal)
                && IsExpandable(child)
                && TryReadRect(child, out rect))
            {
                button = child;
                return true;
            }

            child = TryNextSibling(walker, child);
            guard++;
        }

        return false;
    }

    private static bool IsExpandable(AutomationElement element)
    {
        try
        {
            return element.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out _);
        }
        catch (ElementNotAvailableException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    // ------------------------------------------------------------------ small UIA helpers
    //
    // Every property read crosses into the target process, so each one is individually guarded: a
    // node that disappears between two calls must degrade the snapshot, not abort the walk.

    private static AutomationElement? TryFirstChild(TreeWalker walker, AutomationElement element)
    {
        try
        {
            return walker.GetFirstChild(element);
        }
        catch (ElementNotAvailableException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static AutomationElement? TryNextSibling(TreeWalker walker, AutomationElement element)
    {
        try
        {
            return walker.GetNextSibling(element);
        }
        catch (ElementNotAvailableException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static AutomationElement? TryParent(TreeWalker walker, AutomationElement element)
    {
        try
        {
            return walker.GetParent(element);
        }
        catch (ElementNotAvailableException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static string TryControlType(AutomationElement element)
    {
        try
        {
            return element.Current.ControlType.ProgrammaticName.Replace("ControlType.", string.Empty, StringComparison.Ordinal);
        }
        catch (ElementNotAvailableException)
        {
            return string.Empty;
        }
        catch (InvalidOperationException)
        {
            return string.Empty;
        }
    }

    private static bool TryReadProperties(
        AutomationElement element,
        out string controlType,
        out string name,
        out string automationId,
        out string className)
    {
        controlType = string.Empty;
        name = string.Empty;
        automationId = string.Empty;
        className = string.Empty;
        try
        {
            var current = element.Current;
            controlType = current.ControlType.ProgrammaticName.Replace(
                "ControlType.",
                string.Empty,
                StringComparison.Ordinal);
            name = current.Name ?? string.Empty;
            automationId = current.AutomationId ?? string.Empty;
            className = current.ClassName ?? string.Empty;
            return true;
        }
        catch (ElementNotAvailableException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static bool TryReadRect(AutomationElement element, out IntRect rect)
    {
        rect = default;
        try
        {
            var bounds = element.Current.BoundingRectangle;
            if (double.IsNaN(bounds.X) || double.IsInfinity(bounds.X)
                || double.IsNaN(bounds.Y) || double.IsInfinity(bounds.Y)
                || double.IsNaN(bounds.Width) || double.IsInfinity(bounds.Width)
                || double.IsNaN(bounds.Height) || double.IsInfinity(bounds.Height))
            {
                return false;
            }

            rect = new IntRect(
                (int)Math.Round(bounds.X),
                (int)Math.Round(bounds.Y),
                (int)Math.Round(bounds.Width),
                (int)Math.Round(bounds.Height));

            // Windows parks a minimised or hidden window at (-32000, -32000), and Chromium lays its
            // tree out around the same sentinel. A reference there is not a reference.
            return !rect.IsEmpty && !OverlayLayoutCalculator.IsUnusableRect(rect);
        }
        catch (ElementNotAvailableException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }
}
