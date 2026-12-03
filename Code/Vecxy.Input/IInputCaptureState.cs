using Vecxy.Assets;

namespace Vecxy.Input;

public interface IInputCaptureState
{
    bool SuppressKeyboard { get; set; }
    bool SuppressMouse { get; set; }
    // Defaults preserve existing custom capture implementations.
    bool SuppressMouseMotion { get => false; set { } }
    bool SuppressMouseButtons { get => false; set { } }
    EKeyboardKey SuppressedKey { get => EKeyboardKey.Undefined; set { } }
}

/// <summary>Independent capture leases compose with document UI capture; disposing one never releases another.</summary>
public interface IInputCaptureService
{
    bool IsCaptured { get; }
    IDisposable Acquire();
}

internal sealed class InputCaptureState : IInputCaptureState, IInputCaptureService
{
    private int _leases;
    private bool _keyboard, _mouse, _motion, _buttons;
    public bool IsCaptured => _leases > 0;
    public bool SuppressKeyboard { get => _keyboard || IsCaptured; set => _keyboard = value; }
    public bool SuppressMouse { get => _mouse || IsCaptured; set => _mouse = value; }
    public bool SuppressMouseMotion { get => _motion || IsCaptured; set => _motion = value; }
    public bool SuppressMouseButtons { get => _buttons || IsCaptured; set => _buttons = value; }
    public EKeyboardKey SuppressedKey { get; set; }

    public IDisposable Acquire()
    {
        _leases++;
        return new Lease(this);
    }

    private sealed class Lease(InputCaptureState owner) : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            owner._leases--;
        }
    }
}
