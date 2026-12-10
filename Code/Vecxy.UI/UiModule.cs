using System.Diagnostics;
using System.Numerics;
using System.Collections.Concurrent;
using Autofac;
using Facebook.Yoga;
using Vecxy.Assets;
using Vecxy.Diagnostics;
using Vecxy.Input;
using Vecxy.Kernel;
using Vecxy.Rendering;

namespace Vecxy.UI;

public interface IUiManager
{
    IReadOnlyList<UiDocument> Documents { get; }
    UiElement? FocusedElement { get; }
    UiDocument Load(string path);
    UiDocument Load(IAssetHandle handle);
    bool Unload(UiDocument document);
    void Focus(UiElement? element, bool focusVisible = false);
}

public sealed class UiModule :
    IModule,
    IModule.IUpdatable,
    IUiManager,
    IUiDiagnostics
{
    public sealed class Definition : AModuleDefinition<UiModule>
    {
        protected override IReadOnlyList<Type> Exports =>
            [typeof(IUiManager), typeof(IUiDiagnostics)];

        protected override void RegisterModule(ContainerBuilder builder)
        {
            builder.RegisterType<UiModule>().AsSelf().SingleInstance();
        }
    }

    private readonly IAssetsManager _assets;
    private readonly IConfigProvider _configs;
    private readonly IInputManager _input;
    private readonly IInputCaptureState _inputCapture;
    private readonly IRenderer _renderer;
    private readonly IRenderOverlayStage _overlays;
    private readonly ITextureResolver _textures;
    private readonly IWindow _window;
    private readonly ITextInputSource _textInput;
    private readonly IClipboard _clipboard;
    private readonly UiRenderer _uiRenderer;
    private readonly IRenderWorldStage? _worldStage;
    private readonly UiPerformanceStatistics _statistics = new();
    private readonly Config _yogaConfig = new();
    private readonly List<UiDocument> _documents = [];
    private ConfigRef<UiConfig>? _settings;
    private UiElement? _pressedElement;
    private UiElement? _focusedElement;
    private UiElement? _draggingElement;
    private UiElement? _dropTarget;
    private readonly List<UiElement> _hoveredElements = [];
    private readonly List<UiElement> _nextHoveredElements = [];
    private UiElement? _scrollCandidate;
    private UiElement? _scrollingElement;
    private UiElement? _scrollbarDragElement;
    private UiElement? _inertiaElement;
    private UiDocument? _pressedDocument;
    private readonly Dictionary<int, (UiElement Element, UiDocument Document)> _touchCaptures = [];
    private Vector2 _pressPosition;
    private Vector2 _lastPointerPosition;
    private Vector2 _pressLayoutPosition, _lastLayoutPosition;
    private Vector2 _scrollVelocity;
    private float _scrollbarThumbGrabOffset;
    private Vector2 _cachedHitPoint = new(float.NaN, float.NaN);
    private UiElement? _cachedHitElement;
    private UiDocument? _cachedHitDocument;
    private int _cachedHitSignature = int.MinValue;
    private bool _wasPointerPressed;
    private bool _wasTabPressed;
    private bool _initialized;
    private bool _disposed;
    private readonly ConcurrentQueue<IWindow.KeyEvent> _keyEvents = new();
    private readonly ConcurrentQueue<TextInputEvent> _textEvents = new();

    public IReadOnlyList<UiDocument> Documents => _documents;
    public UiElement? FocusedElement => _focusedElement;
    public UiPerformanceStatistics Statistics => _statistics;

    public UiModule(
        IAssetsManager assets,
        IConfigProvider configs,
        IInputManager input,
        IInputCaptureState inputCapture,
        IRenderer renderer,
        IRenderOverlayStage overlays,
        ITextureResolver textures,
        IGraphicsDeviceProvider graphics,
        IWindow window,
        ITextInputSource textInput,
        IClipboard clipboard,
        IRenderWorldStage? worldStage = null)
    {
        _worldStage = worldStage;
        _assets = assets;
        _configs = configs;
        _input = input;
        _inputCapture = inputCapture;
        _renderer = renderer;
        _overlays = overlays;
        _textures = textures;
        _window = window;
        _textInput = textInput;
        _clipboard = clipboard;
        _uiRenderer = new UiRenderer(graphics.GraphicsDevice, textures, _statistics);
        _yogaConfig.SetUseWebDefaults(false);
        _yogaConfig.SetPointScaleFactor(1.0f);
    }

    public UiDocument Load(string path)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var source = _assets.Load<UiDocumentAsset>(path);
        try
        {
            var document = new UiDocument(
                _assets,
                _textures,
                _yogaConfig,
                source,
                element => Focus(element));
            _documents.Add(document);
            return document;
        }
        catch
        {
            source.Dispose();
            throw;
        }
    }

    public UiDocument Load(IAssetHandle handle) => Load(_assets.GetPath(handle));

    public bool Unload(UiDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (!_documents.Remove(document))
            return false;
        if (_focusedElement is not null && document.Root.DescendantsAndSelf().Contains(_focusedElement))
            Focus(null);
        if (ReferenceEquals(_cachedHitDocument, document))
        { _cachedHitDocument = null; _cachedHitElement = null; _cachedHitSignature = int.MinValue; }
        _uiRenderer.ReleaseDocument(document);
        document.Dispose();
        return true;
    }

    public void Focus(UiElement? element, bool focusVisible = false)
    {
        if (element is { IsFocusable: false })
            element = null;
        if (ReferenceEquals(_focusedElement, element))
        {
            if (element is not null)
                element.IsFocusVisible = focusVisible;
            return;
        }

        var previous = _focusedElement;
        _focusedElement = element;
        if (previous is not null)
        {
            previous.IsFocused = false;
            previous.IsFocusVisible = false;
            previous.RaiseBlurred();
        }
        if (element is not null)
        {
            element.IsFocused = true;
            element.IsFocusVisible = focusVisible;
            element.RaiseFocused();
        }
    }

    public void OnInitialize()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_initialized)
            return;
        _assets.RegisterImporter<UiDocumentAsset>(new UiDocumentAssetImporter());
        _assets.RegisterImporter<UiStyleSheetAsset>(new UiStyleSheetAssetImporter());
        _assets.RegisterImporter<UiFontAsset>(new UiFontAssetImporter());
        _assets.RegisterImporter<UiSpriteAtlasAsset>(new UiSpriteAtlasAssetImporter());
        _settings = _configs.LoadConfig<UiConfig>("Configs/UI.yaml");
        _overlays.RegisterGameOverlay(RenderOverlay);
        _worldStage?.RegisterWorldSurfaces(CollectWorldSurfaces);
        _window.KeyChanged += OnKeyChanged;
        _textInput.TextInput += OnTextInput;
        _textInput.CompositionCommitted += OnTextInput;
        _initialized = true;
    }

    public void OnUpdate(float deltaTime)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_initialized)
            return;

        _statistics.BeginFrame(deltaTime);
        var updateStarted = Stopwatch.GetTimestamp();
        var allocatedBeforeUpdate = GC.GetAllocatedBytesForCurrentThread();
        double layoutMilliseconds = 0;
        double refreshMilliseconds = 0;
        double styleMilliseconds = 0;
        double layoutApplyMilliseconds = 0;
        double yogaMilliseconds = 0;
        double arrangeMilliseconds = 0;
        double gridMilliseconds = 0;
        double scrollExtentMilliseconds = 0;
        double textMeasureMilliseconds = 0;
        var styledElements = 0;
        var layoutNodes = 0;
        var arrangedNodes = 0;
        var textMeasureCount = 0;
        var fullLayouts = 0;
        double animationMilliseconds = 0;
        long layoutAllocatedBytes = 0;
        long animationAllocatedBytes = 0;
        foreach (var document in _documents)
        {
            try
            {
                var started = Stopwatch.GetTimestamp();
                var allocatedBeforePhase = GC.GetAllocatedBytesForCurrentThread();
                document.Canvas?.UpdateView(_renderer.GameOutputWidth, _renderer.GameOutputHeight, Settings,
                    _input.MouseDelta,_window.IsCursorCaptured);
                var worldCanvas = document.RenderMode == EUiRenderMode.WorldSpace ? document.Canvas : null;
                var width = _renderer.GameOutputWidth; var height = _renderer.GameOutputHeight;
                if (worldCanvas is not null && worldCanvas.TryGetPlane(out var plane)) { width = plane.Width; height = plane.Height; }
                var layoutSettings = worldCanvas?.WorldSettings ?? Settings;
                var metrics = document.Layout(width, height, layoutSettings);
                layoutMilliseconds += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                layoutAllocatedBytes += GC.GetAllocatedBytesForCurrentThread() - allocatedBeforePhase;
                refreshMilliseconds += metrics.RefreshMilliseconds;
                styleMilliseconds += metrics.StyleMilliseconds;
                styledElements += metrics.StyledElements;
                if (metrics.LayoutPerformed)
                {
                    fullLayouts++;
                    layoutApplyMilliseconds += metrics.Layout.ApplyMilliseconds;
                    yogaMilliseconds += metrics.Layout.YogaMilliseconds;
                    arrangeMilliseconds += metrics.Layout.ArrangeMilliseconds;
                    gridMilliseconds += metrics.Layout.GridMilliseconds;
                    scrollExtentMilliseconds += metrics.Layout.ScrollMilliseconds;
                    textMeasureMilliseconds += metrics.Layout.TextMeasureMilliseconds;
                    layoutNodes += metrics.Layout.AppliedNodes;
                    arrangedNodes += metrics.Layout.ArrangedNodes;
                    textMeasureCount += metrics.Layout.TextMeasureCount;
                }
                started = Stopwatch.GetTimestamp();
                allocatedBeforePhase = GC.GetAllocatedBytesForCurrentThread();
                document.UpdateAnimations(
                    deltaTime,
                    width, height, layoutSettings);
                animationMilliseconds += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                animationAllocatedBytes += GC.GetAllocatedBytesForCurrentThread() - allocatedBeforePhase;
            }
            catch (Exception exception)
            {
                Logger.Error(exception, $"Could not update UI document: {document.Path}");
            }
        }

        var inputStarted = Stopwatch.GetTimestamp();
        double hitTestMilliseconds = 0;
        if (_inputCapture is IInputCaptureService { IsCaptured: true })
        {
            // Modal tools own raw input too: do not click or type through to a game document.
            CancelInputForModal();
        }
        else
        {
            UpdateScrollInertia(deltaTime);

            var pointer = _renderer.ScreenToGameOutput(_input.PointerPosition);
            var hitTestStarted = Stopwatch.GetTimestamp();
            var hit = HitTest(pointer, out var hitDocument);
            DispatchTouchEvents();
            hitTestMilliseconds = Stopwatch.GetElapsedTime(hitTestStarted).TotalMilliseconds;

            _nextHoveredElements.Clear();
            // Touch has no persistent hover state. Applying both :hover and :active
            // doubles style work on every mobile press.
            if (_input.PointerKind == EPointerKind.Mouse)
                for (var hovered = hit; hovered is not null; hovered = hovered.Parent)
                    _nextHoveredElements.Add(hovered);
            foreach (var hovered in _hoveredElements)
                if (!_nextHoveredElements.Contains(hovered))
                    hovered.IsHovered = false;
            foreach (var hovered in _nextHoveredElements)
                if (!_hoveredElements.Contains(hovered))
                    hovered.IsHovered = true;
            _hoveredElements.Clear();
            _hoveredElements.AddRange(_nextHoveredElements);

            HandleKeyboardFocus();
            DispatchTextEditingInput();
            HandleScrolling(hit);

            var activationCanvas = (hitDocument ?? _pressedDocument)?.Canvas ?? _documents.Select(d => d.Canvas).FirstOrDefault(c => c?.CapturesMouseLook == true);
            var activationKey = activationCanvas is { Interactive: true, RenderMode: EUiRenderMode.WorldSpace } ? activationCanvas.ActivationKey : EKeyboardKey.Undefined;
            var keyPressed = _focusedElement is not UiInputField && activationKey != EKeyboardKey.Undefined && _input.IsKeyPressed(activationKey);
            var anyWorldKeyPressed = _focusedElement is not UiInputField && _documents.Any(d => d.CanRender && d.Canvas is
                { Interactive: true, RenderMode: EUiRenderMode.WorldSpace } c && c.ActivationKey != EKeyboardKey.Undefined && _input.IsKeyPressed(c.ActivationKey));
            var pointerPressed = _input.IsPrimaryPointerPressed || keyPressed;
            var pointerCancelled = _input.Touches.Any(touch =>
                touch.IsPrimary && touch.Phase == ETouchPhase.Cancelled);
            if (pointerPressed && !_wasPointerPressed)
            {
                _pressedElement = hit;
                _pressedDocument = hitDocument;
                _scrollCandidate = FindScrollable(hit, preferHorizontal: false);
                _scrollingElement = null;
                _scrollbarDragElement = TryStartScrollbarDrag(hit, hitDocument, pointer);
                _inertiaElement = null;
                _scrollVelocity = Vector2.Zero;
                _pressPosition = pointer;
                _lastPointerPosition = pointer;
                _pressLayoutPosition = _lastLayoutPosition = hitDocument?.ToLayoutPoint(pointer) ?? pointer;
                Focus(hit, false);
                hit?.RaisePointerPressed(new UiPointerEvent(hitDocument!.ToLayoutPoint(pointer), Vector2.Zero));
                if (hit is UiInputField inputField)
                    inputField.BeginPointerSelection(hitDocument!.ToLayoutPoint(pointer));
                if (_pressedElement is not null)
                    _pressedElement.IsActive = true;
            }
            else if (pointerPressed && _wasPointerPressed && _pressedElement is { } pressed)
            {
                var layoutPoint = _pressedDocument?.ToLayoutPoint(pointer) ?? pointer;
                var pointerDelta = layoutPoint - _lastLayoutPosition;
                if (_pressedDocument is not null)
                    pressed.RaisePointerMoved(new UiPointerEvent(_pressedDocument.ToLayoutPoint(pointer), pointerDelta));
                if (_pressedElement is UiInputField selectingInput && _pressedDocument is not null)
                    selectingInput.UpdatePointerSelection(_pressedDocument.ToLayoutPoint(pointer));
                if (_scrollbarDragElement is not null)
                    DragScrollbar(pointer);
                var threshold = Settings.DragScrollThreshold;
                var pressMovement = layoutPoint - _pressLayoutPosition;
                var exceededThreshold = pressMovement.LengthSquared() >= threshold * threshold;

                if (_scrollbarDragElement is null && _scrollingElement is null && _draggingElement is null && exceededThreshold &&
                    _scrollCandidate is { } scrollCandidate &&
                    MovementMatchesScrollAxis(scrollCandidate, pressMovement))
                {
                    _scrollingElement = scrollCandidate;
                    pressed.IsActive = false;
                }
                else if (_scrollingElement is null && _draggingElement is null &&
                         pressed.IsDraggable && exceededThreshold)
                {
                    _draggingElement = pressed;
                    pressed.IsDragging = true;
                    pressed.RaiseDragStarted();
                }

                if (_scrollbarDragElement is not null)
                {
                    // The thumb owns this pointer sequence; do not start content dragging.
                }
                else if (_scrollingElement is not null)
                    DragScroll(pointerDelta, deltaTime);
                else if (_draggingElement is not null)
                    SetDropTarget(FindDropTarget(hit, _draggingElement));

                _lastPointerPosition = pointer;
                _lastLayoutPosition = layoutPoint;
            }
            else if (!pointerPressed && _wasPointerPressed)
            {
                var releasedElement = _pressedElement;
                _pressedElement = null;
                if (releasedElement is not null)
                {
                    releasedElement.RaisePointerReleased(new UiPointerEvent(
                        _pressedDocument?.ToLayoutPoint(pointer) ?? pointer,
                        Vector2.Zero));
                    if (releasedElement is UiInputField inputField)
                        inputField.EndPointerSelection();
                    releasedElement.IsActive = false;
                    if (_scrollingElement is not null)
                    {
                        _inertiaElement = _scrollingElement;
                        _scrollingElement = null;
                    }
                    else if (_draggingElement is not null)
                    {
                        _dropTarget?.RaiseDropped(_draggingElement);
                        _draggingElement.IsDragging = false;
                        _draggingElement.RaiseDragEnded();
                        _draggingElement = null;
                        SetDropTarget(null);
                    }
                    else if (!pointerCancelled && ReferenceEquals(releasedElement, hit))
                        releasedElement.RaiseClicked(
                            _pressedDocument?.ToLayoutPoint(pointer) ?? pointer);
                }
                _scrollbarDragElement = null;
                _scrollCandidate = null;
                _pressedDocument = null;
            }

            _wasPointerPressed = _input.IsPrimaryPointerPressed || anyWorldKeyPressed;
            var hoveredInput = hit is not null || _pressedElement is not null || _scrollingElement is not null;
            var pointerCanvas = (hitDocument ?? _pressedDocument)?.Canvas;
            var lookRay = pointerCanvas?.UsesViewRay ?? false;
            var surfaceCapture = _documents.Any(d => d.CanRender && d.Canvas is { CapturesMouseLook: true });
            _inputCapture.SuppressMouse = hoveredInput && !lookRay && !surfaceCapture;
            _inputCapture.SuppressMouseButtons = hoveredInput || surfaceCapture;
            _inputCapture.SuppressMouseMotion = surfaceCapture || hoveredInput && !lookRay;
            _inputCapture.SuppressedKey = activationKey;
            _inputCapture.SuppressKeyboard =
                _focusedElement?.TagName is "input" or "input-field" or "textarea" or "select";
            if (_focusedElement is UiInputField focusedInput)
                focusedInput.UpdateInput(deltaTime);
        }
        var inputMilliseconds = Stopwatch.GetElapsedTime(inputStarted).TotalMilliseconds;
        var totalAllocatedBytes = GC.GetAllocatedBytesForCurrentThread() - allocatedBeforeUpdate;
        _statistics.RecordUpdate(
            Stopwatch.GetElapsedTime(updateStarted).TotalMilliseconds,
            layoutMilliseconds,
            refreshMilliseconds,
            styleMilliseconds,
            layoutApplyMilliseconds,
            yogaMilliseconds,
            arrangeMilliseconds,
            gridMilliseconds,
            scrollExtentMilliseconds,
            textMeasureMilliseconds,
            animationMilliseconds,
            hitTestMilliseconds,
            inputMilliseconds,
            styledElements,
            layoutNodes,
            arrangedNodes,
            textMeasureCount,
            fullLayouts,
            totalAllocatedBytes,
            layoutAllocatedBytes,
            animationAllocatedBytes,
            Math.Max(0, totalAllocatedBytes - layoutAllocatedBytes - animationAllocatedBytes));
    }

    private void CancelInputForModal()
    {
        while (_keyEvents.TryDequeue(out _)) { }
        while (_textEvents.TryDequeue(out _)) { }
        if (_pressedElement is UiInputField field) field.EndPointerSelection();
        if (_pressedElement is not null) _pressedElement.IsActive = false;
        if (_draggingElement is not null)
        {
            _draggingElement.IsDragging = false;
            _draggingElement.RaiseDragEnded();
        }
        foreach (var hovered in _hoveredElements) hovered.IsHovered = false;
        _hoveredElements.Clear();
        _nextHoveredElements.Clear();
        _pressedElement = _draggingElement = _scrollCandidate = _scrollingElement = _scrollbarDragElement = _inertiaElement = null;
        _pressedDocument = null;
        _scrollVelocity = Vector2.Zero;
        _touchCaptures.Clear();
        SetDropTarget(null);
        Focus(null);
        _wasPointerPressed = _input.IsPrimaryPointerPressed;
        _wasTabPressed = _input.IsKeyPressed(EKeyboardKey.Tab);
        _inputCapture.SuppressMouse = _inputCapture.SuppressMouseMotion = _inputCapture.SuppressMouseButtons = false;
        _inputCapture.SuppressKeyboard = false;
        _inputCapture.SuppressedKey = EKeyboardKey.Undefined;
    }

    private UiElement? HitTest(Vector2 outputPoint, out UiDocument? hitDocument)
    {
        var signature = new HashCode();
        signature.Add(_renderer.GameOutputWidth);
        signature.Add(_renderer.GameOutputHeight);
        signature.Add(_documents.Count);
        foreach (var document in _documents)
        {
            signature.Add(document.CanRender);
            signature.Add(document.HitTestVersion);
            signature.Add(document.Canvas?.HitSignature ?? 0);
        }
        var currentSignature = signature.ToHashCode();
        if (outputPoint == _cachedHitPoint && currentSignature == _cachedHitSignature)
        {
            hitDocument = _cachedHitDocument;
            return _cachedHitElement;
        }

        for (var index = _documents.Count - 1; index >= 0; index--)
        {
            var document = _documents[index];
            if (!document.CanRender || document.Canvas is { Interactive: false } || document.RenderMode != EUiRenderMode.ScreenOverlay)
                continue;
            var hit = document.Root.HitTest(document.ToLayoutPoint(outputPoint));
            if (hit is null)
                continue;
            return CacheHit(outputPoint, currentSignature, hit, document, out hitDocument);
        }
        UiElement? nearest = null; UiDocument? nearestDocument = null; var nearestDistance = float.PositiveInfinity;
        for (var index = _documents.Count - 1; index >= 0; index--)
        {
            var document = _documents[index];
            if (!document.CanRender || document.RenderMode != EUiRenderMode.WorldSpace || document.Canvas is not { Interactive: true } canvas) continue;
            if (!canvas.TryMapOutputPoint(outputPoint, true, out var pixel, out var distance) || distance >= nearestDistance) continue;
            var hit = document.Root.HitTest(pixel / Math.Max(.0001f, document.LayoutScale));
            if (hit is not null) { nearest = hit; nearestDocument = document; nearestDistance = distance; }
        }
        return CacheHit(outputPoint, currentSignature, nearest, nearestDocument, out hitDocument);
    }

    private UiElement? CacheHit(
        Vector2 point,
        int signature,
        UiElement? element,
        UiDocument? document,
        out UiDocument? hitDocument)
    {
        _cachedHitPoint = point;
        _cachedHitSignature = signature;
        _cachedHitElement = element;
        _cachedHitDocument = document;
        hitDocument = document;
        return element;
    }

    private void DispatchTouchEvents()
    {
        foreach (var touch in _input.Touches)
        {
            var outputPosition = _renderer.ScreenToGameOutput(touch.Position);
            var current = HitTest(outputPosition, out var currentDocument);
            if (touch.Phase == ETouchPhase.Began && current is not null && currentDocument is not null)
            {
                _touchCaptures[touch.Id] = (current, currentDocument);
                current.RaiseTouchStarted(ToUiTouch(touch, currentDocument));
                continue;
            }

            if (!_touchCaptures.TryGetValue(touch.Id, out var capture))
                continue;
            var eventData = ToUiTouch(touch, capture.Document);
            switch (touch.Phase)
            {
                case ETouchPhase.Moved:
                    capture.Element.RaiseTouchMoved(eventData);
                    break;
                case ETouchPhase.Ended:
                    capture.Element.RaiseTouchEnded(eventData);
                    _touchCaptures.Remove(touch.Id);
                    break;
                case ETouchPhase.Cancelled:
                    capture.Element.RaiseTouchCancelled(eventData);
                    _touchCaptures.Remove(touch.Id);
                    break;
            }
        }
    }

    private UiTouchEvent ToUiTouch(TouchPoint touch, UiDocument document)
    {
        var current = _renderer.ScreenToGameOutput(touch.Position);
        var previous = _renderer.ScreenToGameOutput(touch.Position - touch.Delta);
        return new UiTouchEvent(
            touch.Id,
            document.ToLayoutPoint(current),
            document.ToLayoutPoint(current) - document.ToLayoutPoint(previous),
            touch.Pressure,
            touch.IsPrimary);
    }

    private static bool MovementMatchesScrollAxis(UiElement element, Vector2 movement)
    {
        var horizontal = element.CanScrollHorizontally;
        var vertical = element.CanScrollVertically;
        return horizontal && vertical ||
               horizontal && Math.Abs(movement.X) >= Math.Abs(movement.Y) ||
               vertical && Math.Abs(movement.Y) >= Math.Abs(movement.X);
    }

    private void DragScroll(Vector2 outputDelta, float deltaTime)
    {
        if (_scrollingElement is not { } element)
            return;
        var requested = -outputDelta;
        if (!element.CanScrollHorizontally)
            requested.X = 0.0f;
        if (!element.CanScrollVertically)
            requested.Y = 0.0f;

        var before = element.ScrollOffset;
        element.ScrollBy(requested);
        var applied = element.ScrollOffset - before;
        if (deltaTime <= 0.0001f)
            return;
        var instantaneous = applied / deltaTime;
        _scrollVelocity = Vector2.Lerp(_scrollVelocity, instantaneous, 0.45f);
    }

    private UiElement? TryStartScrollbarDrag(UiElement? hit, UiDocument? document, Vector2 outputPointer)
    {
        if (document is null)
            return null;
        var element = FindScrollable(hit, preferHorizontal: false);
        if (element is null || !element.CanScrollVertically)
            return null;

        var point = document.ToLayoutPoint(outputPointer);
        var bounds = element.Bounds;
        var width = Math.Max(1.0f, UiLayout.ResolvePoints(
            element.ComputedStyle.ScrollbarWidth, bounds.Width, bounds.Height));
        var trackLeft = bounds.Right - width;
        if (point.X < trackLeft || point.X > bounds.Right || point.Y < bounds.Top || point.Y > bounds.Bottom)
            return null;

        var maximum = Math.Max(0.001f, element.ScrollExtent.Y - bounds.Height);
        var ratio = Math.Clamp(bounds.Height / element.ScrollExtent.Y, 0.05f, 1.0f);
        var thumbHeight = bounds.Height * ratio;
        var thumbTop = bounds.Top + (bounds.Height - thumbHeight) * (element.ScrollOffset.Y / maximum);
        if (point.Y < thumbTop || point.Y > thumbTop + thumbHeight)
            return null;

        _scrollbarThumbGrabOffset = point.Y - thumbTop;
        return element;
    }

    private void DragScrollbar(Vector2 outputPointer)
    {
        if (_scrollbarDragElement is not { } element || _pressedDocument is null)
            return;

        var point = _pressedDocument.ToLayoutPoint(outputPointer);
        var bounds = element.Bounds;
        var maximum = Math.Max(0.0f, element.ScrollExtent.Y - bounds.Height);
        if (maximum <= 0.0f)
            return;
        var ratio = Math.Clamp(bounds.Height / element.ScrollExtent.Y, 0.05f, 1.0f);
        var thumbHeight = bounds.Height * ratio;
        var travel = Math.Max(0.001f, bounds.Height - thumbHeight);
        var thumbTop = Math.Clamp(point.Y - _scrollbarThumbGrabOffset, bounds.Top, bounds.Bottom - thumbHeight);
        element.ScrollTo(new Vector2(element.ScrollOffset.X, maximum * ((thumbTop - bounds.Top) / travel)));
    }

    private void UpdateScrollInertia(float deltaTime)
    {
        if (_inertiaElement is not { } element || deltaTime <= 0.0f)
            return;

        var speed = _scrollVelocity.Length();
        if (speed < 8.0f || !float.IsFinite(speed))
        {
            _inertiaElement = null;
            _scrollVelocity = Vector2.Zero;
            return;
        }

        var before = element.ScrollOffset;
        element.ScrollBy(_scrollVelocity * deltaTime);
        var applied = element.ScrollOffset - before;
        if (Math.Abs(applied.X) < 0.001f)
            _scrollVelocity.X = 0.0f;
        if (Math.Abs(applied.Y) < 0.001f)
            _scrollVelocity.Y = 0.0f;

        speed = _scrollVelocity.Length();
        if (speed <= 0.0f)
        {
            _inertiaElement = null;
            return;
        }
        var replacement = Math.Max(0.0f, speed - Settings.ScrollDeceleration * deltaTime);
        _scrollVelocity *= replacement / speed;
    }

    private void HandleScrolling(UiElement? hit)
    {
        var wheel = _input.MouseWheelDelta;
        if (wheel.LengthSquared() <= float.Epsilon)
            return;

        var scrollable = FindScrollable(hit, preferHorizontal:
            _input.IsKeyPressed(EKeyboardKey.LeftShift) ||
            _input.IsKeyPressed(EKeyboardKey.RightShift));
        if (scrollable is null)
            return;

        _inertiaElement = null;
        _scrollVelocity = Vector2.Zero;

        var speed = Settings.ScrollSpeed;
        if ((_input.IsKeyPressed(EKeyboardKey.LeftShift) ||
             _input.IsKeyPressed(EKeyboardKey.RightShift)) && wheel.X == 0.0f)
            wheel = new Vector2(wheel.Y, 0.0f);
        scrollable.ScrollBy(new Vector2(-wheel.X, -wheel.Y) * speed);
    }

    private static UiElement? FindScrollable(UiElement? element, bool preferHorizontal)
    {
        for (; element is not null; element = element.Parent)
        {
            if (preferHorizontal && element.CanScrollHorizontally)
                return element;
            if (element.CanScrollVertically || element.CanScrollHorizontally)
                return element;
        }
        return null;
    }

    private void HandleKeyboardFocus()
    {
        var tabPressed = _input.IsKeyPressed(EKeyboardKey.Tab);
        if (tabPressed && !_wasTabPressed)
        {
            var backwards =
                _input.IsKeyPressed(EKeyboardKey.LeftShift) ||
                _input.IsKeyPressed(EKeyboardKey.RightShift);
            var candidates = _documents
                .Where(document => document.CanRender && document.Canvas is not { Interactive: false })
                .SelectMany(document => document.Root.DescendantsAndSelf())
                .Where(element =>
                    element.IsFocusable &&
                    element.IsRendered)
                .ToArray();
            if (candidates.Length > 0)
            {
                var current = Array.IndexOf(candidates, _focusedElement);
                var next = backwards
                    ? (current <= 0 ? candidates.Length - 1 : current - 1)
                    : (current + 1) % candidates.Length;
                Focus(candidates[next], true);
            }
        }
        _wasTabPressed = tabPressed;
    }

    private static UiElement? FindDropTarget(UiElement? hit, UiElement source)
    {
        for (var candidate = hit; candidate is not null; candidate = candidate.Parent)
        {
            if (!ReferenceEquals(candidate, source) && candidate.AcceptsDrop && !candidate.IsDisabled)
                return candidate;
        }
        return null;
    }

    private void SetDropTarget(UiElement? element)
    {
        if (ReferenceEquals(_dropTarget, element))
            return;
        if (_dropTarget is not null)
            _dropTarget.IsDropTarget = false;
        _dropTarget = element;
        if (_dropTarget is not null)
            _dropTarget.IsDropTarget = true;
    }

    private void CollectWorldSurfaces(RenderWorldContext context, ICollection<WorldRenderSurface> surfaces)
    {
        if (!_initialized || _documents.Count == 0) return;
        foreach (var document in _documents)
        {
            if (!document.CanRender || document.RenderMode != EUiRenderMode.WorldSpace ||
                document.Canvas is not { } canvas || canvas.SceneInstance != context.Scene ||
                !canvas.TryGetPlane(out var plane)) continue;
            if (!canvas.DoubleSided && Vector3.Dot(new Vector3(plane.CanvasToWorld.M31, plane.CanvasToWorld.M32,
                    plane.CanvasToWorld.M33), context.Camera.Transform.WorldPosition - plane.Center) <= 0) continue;
            var ignorePost = canvas.IgnorePostProcessing;
            surfaces.Add(new WorldRenderSurface(plane.Center, ignorePost, mask =>
            {
                try { _uiRenderer.Draw(_documents, context.Width, context.Height, Settings,
                    context with { PostProcessMask = mask }, document); }
                catch (Exception exception) { Logger.Error(exception, "Could not render WorldSpace UI."); }
            }));
        }
    }

    private void RenderOverlay(RenderOverlayContext context)
    {
        if (!_initialized || _documents.Count == 0)
            return;
        try
        {
            _uiRenderer.Draw(_documents, context.Width, context.Height, Settings);
        }
        catch (Exception exception)
        {
            Logger.Error(exception, "Could not render Vecxy UI.");
        }
    }

    public void OnShutdown()
    {
        if (!_initialized)
            return;
        _overlays.UnregisterGameOverlay(RenderOverlay);
        _worldStage?.UnregisterWorldSurfaces(CollectWorldSurfaces);
        _inputCapture.SuppressMouse = _inputCapture.SuppressMouseButtons = _inputCapture.SuppressMouseMotion = false;
        _inputCapture.SuppressedKey = EKeyboardKey.Undefined;
        _window.KeyChanged -= OnKeyChanged;
        _textInput.TextInput -= OnTextInput;
        _textInput.CompositionCommitted -= OnTextInput;
        foreach (var document in _documents)
            document.Dispose();
        _documents.Clear();
        _assets.UnregisterImporter<UiStyleSheetAsset>();
        _assets.UnregisterImporter<UiDocumentAsset>();
        _assets.UnregisterImporter<UiSpriteAtlasAsset>();
        _assets.UnregisterImporter<UiFontAsset>();
        _settings?.Dispose();
        _settings = null;
        _pressedElement = null;
        _pressedDocument = null;
        _scrollCandidate = null;
        _scrollingElement = null;
        _inertiaElement = null;
        _scrollVelocity = Vector2.Zero;
        _touchCaptures.Clear();
        _hoveredElements.Clear();
        _nextHoveredElements.Clear();
        _wasPointerPressed = false;
        Focus(null);
        _draggingElement = null;
        SetDropTarget(null);
        _inputCapture.SuppressMouse = false;
        _inputCapture.SuppressKeyboard = false;
        _initialized = false;
    }

    private void OnKeyChanged(IWindow.KeyEvent value)
    {
        if (value.IsPressed)
            _keyEvents.Enqueue(value);
    }

    private void OnTextInput(TextInputEvent value) => _textEvents.Enqueue(value);

    private void DispatchTextEditingInput()
    {
        if (_focusedElement is not UiInputField input)
        {
            while (_keyEvents.TryDequeue(out _)) { }
            while (_textEvents.TryDequeue(out _)) { }
            return;
        }
        while (_keyEvents.TryDequeue(out var keyEvent))
        {
            var key = Enum.IsDefined(typeof(EKeyboardKey), keyEvent.Key) ? (EKeyboardKey)keyEvent.Key : EKeyboardKey.Undefined;
            if (key != EKeyboardKey.Tab)
                input.HandleKey(key, (keyEvent.Modifiers & KeyModifiers.Shift) != 0, (keyEvent.Modifiers & KeyModifiers.Primary) != 0, _clipboard);
        }
        while (_textEvents.TryDequeue(out var textEvent))
            if (textEvent.Text.All(character => !char.IsControl(character)))
                input.HandleTextInput(textEvent.Text);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        OnShutdown();
        _uiRenderer.Dispose();
        _disposed = true;
    }

    private UiConfig Settings => _settings?.TryGetValue(out var value) == true
        ? value!
        : new UiConfig();
}
