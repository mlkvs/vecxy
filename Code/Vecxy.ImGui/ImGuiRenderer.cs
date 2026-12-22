using ImGuiNET;
using DearImGui = ImGuiNET.ImGui;
using Silk.NET.Input;
using Silk.NET.OpenGL;
using Silk.NET.OpenGL.Extensions.ImGui;
using System.Runtime.InteropServices;
using Vecxy.Kernel;
using Vecxy.Rendering;

namespace Vecxy.ImGui;

public sealed class ImGuiRenderer(
    IWindow window) : IDisposable
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private unsafe delegate byte* GetClipboardTextDelegate(nint userData);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private unsafe delegate void SetClipboardTextDelegate(
        nint userData,
        byte* text);

    private ImGuiController? _controller;
    private GL? _gl;
    private IKeyboard? _keyboard;
    private GetClipboardTextDelegate? _getClipboardText;
    private SetClipboardTextDelegate? _setClipboardText;
    private nint _clipboardText;
    private bool _disposed;
    private bool _resetLayoutRequested;

    public unsafe void Initialize(string? fontPath = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_controller is not null)
            return;

        if (window is not Window nativeWindow)
        {
            throw new NotSupportedException(
                $"ImGui requires the Silk.NET window, but received '{window.GetType().FullName}'.");
        }

        var native = nativeWindow.NativeWindow;
        var input = nativeWindow.InputContext;

        _keyboard = input.Keyboards.FirstOrDefault() ??
            throw new InvalidOperationException(
                "ImGui requires at least one keyboard.");
        _getClipboardText = GetClipboardText;
        _setClipboardText = SetClipboardText;

        window.MakeCurrent();
        _gl = GL.GetApi(window.GetProcAddress);
        _controller = new ImGuiController(
            _gl,
            native,
            input,
            onConfigureIO: () => ConfigureImGui(fontPath));
    }

    public void BeginFrame(float deltaTime)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        MakeCurrent();

        if (_resetLayoutRequested)
        {
            DearImGui.LoadIniSettingsFromMemory(string.Empty);
            _resetLayoutRequested = false;
        }

        _controller?.Update(Math.Max(deltaTime, 0.000001f));
    }

    public void MakeCurrent() => _controller?.MakeCurrent();

    public void Render()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _controller?.Render();
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _controller?.Dispose();
        _controller = null;
        _keyboard = null;
        _getClipboardText = null;
        _setClipboardText = null;
        if (_clipboardText != 0)
        {
            Marshal.FreeCoTaskMem(_clipboardText);
            _clipboardText = 0;
        }
        _gl?.Dispose();
        _gl = null;
    }

    public void ResetLayout()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _resetLayoutRequested = true;
    }

    public unsafe void DisableIniPersistence()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        MakeCurrent();
        DearImGui.GetIO().NativePtr->IniFilename = null;
    }

    private void ConfigureImGui(string? fontPath)
    {
        var io = DearImGui.GetIO();
        if (File.Exists(fontPath))
            io.Fonts.AddFontFromFileTTF(fontPath, 16, default, io.Fonts.GetGlyphRangesCyrillic());
        io.ConfigFlags |= ImGuiConfigFlags.DockingEnable;
        io.GetClipboardTextFn = Marshal.GetFunctionPointerForDelegate(
            _getClipboardText!);
        io.SetClipboardTextFn = Marshal.GetFunctionPointerForDelegate(
            _setClipboardText!);
        io.ClipboardUserData = nint.Zero;
    }

    private unsafe byte* GetClipboardText(nint _)
    {
        if (_clipboardText != 0)
            Marshal.FreeCoTaskMem(_clipboardText);

        _clipboardText = Marshal.StringToCoTaskMemUTF8(
            _keyboard?.ClipboardText ?? string.Empty);
        return (byte*)_clipboardText;
    }

    private unsafe void SetClipboardText(nint _, byte* text)
    {
        if (_keyboard is null)
            return;

        _keyboard.ClipboardText =
            Marshal.PtrToStringUTF8((nint)text) ?? string.Empty;
    }

}
