using Silk.NET.Maths;
using Silk.NET.Input;
using Silk.NET.Windowing;
using Vecxy.Kernel;
using IWindow = Vecxy.Kernel.IWindow;

namespace Vecxy.Rendering;

public sealed class Window : IWindow, IClipboard, ITextInputSource
{
    private int _suppressNextSwap;
#if !ANDROID
    public Silk.NET.Windowing.IWindow NativeWindow => _instance;
#endif
    public IInputContext InputContext =>
        _input ?? throw new InvalidOperationException(
            "Window input is not initialized.");

    public int Width => _instance.FramebufferSize.X;
    public int Height => _instance.FramebufferSize.Y;
    public int ClientWidth => _instance.Size.X;
    public int ClientHeight => _instance.Size.Y;

    public bool IsRunning => _initialized && !_instance.IsClosing;
    public bool IsFullscreen => _isFullscreen;
    public bool IsCursorCaptured { get; private set; }

    public event Action<int, int>? Resized;
    public event Action<IWindow.KeyEvent>? KeyChanged;
    public event Action<TextInputEvent>? TextInput;
    public event Action? CompositionStarted;
    public event Action<TextCompositionEvent>? CompositionUpdated;
    public event Action<TextInputEvent>? CompositionCommitted;
    public event Action? CompositionEnded;
    public event Action<IWindow.MouseButtonEvent>? MouseButtonChanged;
    public event Action<IWindow.MouseMoveEvent>? MouseMoved;
    public event Action<IWindow.MouseWheelEvent>? MouseWheelChanged;
    public event Action<IWindow.TouchEvent>? TouchChanged;

#if ANDROID
    private readonly Silk.NET.Windowing.IView _instance;
#else
    private readonly Silk.NET.Windowing.IWindow _instance;
#endif
    private IInputContext? _input;
    private IMouse? _primaryMouse;
    private Vector2D<int> _windowedSize;
#if !ANDROID
    private Vector2D<int> _windowedPosition;
    private WindowState _windowedState = WindowState.Normal;
#endif

    private bool _initialized;
    private bool _isFullscreen;
    private char? _pendingHighSurrogate;

    public Window(IWindow.Options options)
    {
#if ANDROID
        var viewOptions = ViewOptions.Default;
        viewOptions.API = new GraphicsAPI
        (
            ContextAPI.OpenGLES,
            ContextProfile.Core,
            ContextFlags.Default,
            new APIVersion(3, 0)
        );
        viewOptions.ShouldSwapAutomatically = false;

        _instance = Silk.NET.Windowing.Window.GetView(viewOptions);
        _windowedSize = new Vector2D<int>(options.Width, options.Height);
        _isFullscreen = true;
#else
        var wOptions = WindowOptions.Default;

        wOptions.Title = options.Title;
        wOptions.Size = new Vector2D<int>(options.Width, options.Height);
        wOptions.API = new GraphicsAPI
        (
            ContextAPI.OpenGL,
            ContextProfile.Core,
            ContextFlags.ForwardCompatible,
            new APIVersion(3, 3)
        );
        wOptions.ShouldSwapAutomatically = false;

        _instance = CreateWindow(wOptions, options.MonitorIndex);
        _windowedSize = wOptions.Size;
#endif
    }

#if !ANDROID
    private static Silk.NET.Windowing.IWindow CreateWindow(
        WindowOptions options,
        int? monitorIndex)
    {
        if (monitorIndex is null)
            return Silk.NET.Windowing.Window.Create(options);

        var platform =
            Silk.NET.Windowing.Window.GetWindowPlatform(false) ??
            throw new InvalidOperationException(
                "No desktop window platform is available.");
        var monitors = platform.GetMonitors();
        var monitor = monitors.FirstOrDefault(
            candidate => candidate.Index == monitorIndex.Value);

        if (monitor is not null)
            return monitor.CreateWindow(options);

        var availableIndices = string.Join(
            ", ",
            monitors.Select(candidate => candidate.Index));
        throw new ArgumentOutOfRangeException(
            nameof(monitorIndex),
            monitorIndex,
            $"Monitor index {monitorIndex} was not found. Available monitor indices: {availableIndices}.");
    }
#endif

    public void Initialize()
    {
        Vecxy.Kernel.PlatformTouchSource.Changed += OnPlatformTouch;
        _instance.Initialize();

        _instance.Resize += size => Resized?.Invoke(size.X, size.Y);
        _input = _instance.CreateInput();

        foreach (var keyboard in _input.Keyboards)
        {
            keyboard.KeyDown += OnKeyDown;
            keyboard.KeyUp += OnKeyUp;
            keyboard.KeyChar += OnKeyChar;
        }

        foreach (var mouse in _input.Mice)
        {
            _primaryMouse ??= mouse;
            mouse.MouseDown += OnMouseDown;
            mouse.MouseUp += OnMouseUp;
            mouse.MouseMove += OnMouseMove;
            mouse.Scroll += OnMouseScroll;
        }

        _windowedSize = _instance.Size;
#if !ANDROID
        _windowedPosition = _instance.Position;
#endif
        _initialized = true;
        if (IsCursorCaptured)
            SetCursorCaptured(true);
    }

    public void PollEvents() => _instance.DoEvents();

    public void SuppressNextSwap() => Interlocked.Exchange(ref _suppressNextSwap, 1);

    public void SwapBuffers()
    {
        if (Interlocked.Exchange(ref _suppressNextSwap, 0) != 0)
            return;
        _instance.SwapBuffers();
    }

    public void MakeCurrent() => _instance.GLContext?.MakeCurrent();

    public void Close() => _instance.Close();

    public void ToggleFullscreen()
    {
#if ANDROID
        // Android owns the native surface and always presents it fullscreen.
        _isFullscreen = true;
#else
        if (OperatingSystem.IsLinux() && _instance.Native?.X11 is { } x11 &&
            X11Fullscreen.TrySet(x11.Item1, (nuint)x11.Item2, !_isFullscreen))
        {
            _isFullscreen = !_isFullscreen;
            return; // The window manager delivers the actual size via Resize.
        }

        if (_isFullscreen)
        {
            _instance.WindowState = WindowState.Normal;
            if (_windowedState == WindowState.Maximized)
                _instance.WindowState = WindowState.Maximized;

            _instance.Size = _windowedSize;
            _instance.Position = _windowedPosition;
            _isFullscreen = false;
        }
        else
        {
            _windowedSize = _instance.Size;
            _windowedPosition = _instance.Position;
            _windowedState = _instance.WindowState;
            _instance.WindowState = WindowState.Fullscreen;
            _isFullscreen = true;
        }

        var framebufferSize = _instance.FramebufferSize;
        Resized?.Invoke(framebufferSize.X, framebufferSize.Y);
#endif
    }

    public void SetCursorCaptured(bool captured)
    {
        if (!_initialized)
        {
            IsCursorCaptured = captured;
            return;
        }

        var cursor = _primaryMouse?.Cursor;
        if (cursor is null)
        {
            IsCursorCaptured = false;
            return;
        }

        var targetMode = captured
            ? cursor.IsSupported(CursorMode.Raw)
                ? CursorMode.Raw
                : cursor.IsSupported(CursorMode.Disabled)
                    ? CursorMode.Disabled
                    : CursorMode.Hidden
            : CursorMode.Normal;

        if (!cursor.IsSupported(targetMode))
            return;

        // SDL resets its relative-motion accumulator when Raw is assigned.
        if (cursor.CursorMode != targetMode)
            cursor.CursorMode = targetMode;
        IsCursorCaptured = captured;
    }

    public System.Numerics.Vector2 ClientToFramebuffer(
        System.Numerics.Vector2 position) =>
        new(
            position.X * Width / Math.Max(1.0f, ClientWidth),
            position.Y * Height / Math.Max(1.0f, ClientHeight));

    public System.Numerics.Vector2 FramebufferToClient(
        System.Numerics.Vector2 position) =>
        new(
            position.X * ClientWidth / Math.Max(1.0f, Width),
            position.Y * ClientHeight / Math.Max(1.0f, Height));

    public nint GetProcAddress(string name) =>
        _instance.GLContext?.GetProcAddress(name) ?? 0;

    public void Dispose()
    {
        Vecxy.Kernel.PlatformTouchSource.Changed -= OnPlatformTouch;
        try
        {
            SetCursorCaptured(false);
            _input?.Dispose();
            _instance.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void OnKeyDown(IKeyboard keyboard, Key key, int _2)
    {
        KeyChanged?.Invoke(
            new IWindow.KeyEvent(
                (int)key,
                true,
                Modifiers(keyboard)));
    }

    private void OnKeyUp(IKeyboard keyboard, Key key, int _2)
    {
        KeyChanged?.Invoke(
            new IWindow.KeyEvent(
                (int)key,
                false,
                Modifiers(keyboard)));
    }

    private void OnKeyChar(IKeyboard _, char character)
    {
        if (_pendingHighSurrogate is { } high)
        {
            _pendingHighSurrogate = null;
            if (char.IsLowSurrogate(character))
            {
                TextInput?.Invoke(new TextInputEvent(string.Concat(high, character)));
                return;
            }
            TextInput?.Invoke(new TextInputEvent(high.ToString()));
        }
        if (char.IsHighSurrogate(character))
        {
            _pendingHighSurrogate = character;
            return;
        }
        TextInput?.Invoke(new TextInputEvent(character.ToString()));
    }

    private static KeyModifiers Modifiers(IKeyboard keyboard)
    {
        var result = KeyModifiers.None;
        if (keyboard.IsKeyPressed(Key.ShiftLeft) || keyboard.IsKeyPressed(Key.ShiftRight)) result |= KeyModifiers.Shift;
        if (keyboard.IsKeyPressed(Key.ControlLeft) || keyboard.IsKeyPressed(Key.ControlRight)) result |= KeyModifiers.Control;
        if (keyboard.IsKeyPressed(Key.AltLeft) || keyboard.IsKeyPressed(Key.AltRight)) result |= KeyModifiers.Alt;
        if (keyboard.IsKeyPressed(Key.SuperLeft) || keyboard.IsKeyPressed(Key.SuperRight)) result |= KeyModifiers.Super;
        return result;
    }

    public string? GetText() => _input?.Keyboards.FirstOrDefault()?.ClipboardText;

    public void SetText(string text)
    {
        if (_input?.Keyboards.FirstOrDefault() is { } keyboard)
            keyboard.ClipboardText = text ?? string.Empty;
    }

    // Silk.NET currently exposes committed characters but no portable composition
    // callbacks. These events reserve the backend contract for native IME adapters.
    internal void RaiseCompositionStarted() => CompositionStarted?.Invoke();
    internal void RaiseCompositionUpdated(TextCompositionEvent value) => CompositionUpdated?.Invoke(value);
    internal void RaiseCompositionCommitted(TextInputEvent value) => CompositionCommitted?.Invoke(value);
    internal void RaiseCompositionEnded() => CompositionEnded?.Invoke();

    private void OnMouseDown(IMouse _, MouseButton button)
    {
        MouseButtonChanged?.Invoke(
            new IWindow.MouseButtonEvent(
                (int)button,
                true));
    }

    private void OnMouseUp(IMouse _, MouseButton button)
    {
        MouseButtonChanged?.Invoke(
            new IWindow.MouseButtonEvent(
                (int)button,
                false));
    }

    private void OnMouseMove(IMouse _, System.Numerics.Vector2 position)
    {
        MouseMoved?.Invoke(
            new IWindow.MouseMoveEvent(
                position.X,
                position.Y));
    }

    private void OnMouseScroll(IMouse _, ScrollWheel wheel)
    {
        MouseWheelChanged?.Invoke(
            new IWindow.MouseWheelEvent(
                wheel.X,
                wheel.Y));
    }

    private void OnPlatformTouch(IWindow.TouchEvent eventData) =>
        TouchChanged?.Invoke(eventData);
}
