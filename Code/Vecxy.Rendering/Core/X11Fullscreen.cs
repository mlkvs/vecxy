#if !ANDROID
using System.Runtime.InteropServices;

namespace Vecxy.Rendering;

internal static class X11Fullscreen
{
    // Let the window manager own both transitions. Restoring GLFW's client
    // rectangle while Mutter is reattaching decorations loses the title bar
    // height on every round trip.
    public static bool TrySet(nint display, nuint window, bool enabled)
    {
        if (display == 0 || window == 0) return false;
        var state = XInternAtom(display, "_NET_WM_STATE", 1);
        var fullscreen = XInternAtom(display, "_NET_WM_STATE_FULLSCREEN", 1);
        if (state == 0 || fullscreen == 0) return false;

        var message = new ClientMessage
        {
            Type = 33, // ClientMessage
            Display = display,
            Window = window,
            MessageType = state,
            Format = 32,
            Action = enabled ? 1 : 0,
            Property = fullscreen,
            Source = 1 // application
        };
        const int substructure = (1 << 19) | (1 << 20); // Notify | Redirect
        return XSendEvent(display, XDefaultRootWindow(display), 0, substructure, ref message) != 0;
    }

    // XClientMessageEvent in an XEvent union (24 native longs).
    [StructLayout(LayoutKind.Sequential, Size = 192)]
    private struct ClientMessage
    {
        public int Type;
        public nuint Serial;
        public int SendEvent;
        public nint Display;
        public nuint Window, MessageType;
        public int Format;
        public nint Action;
        public nuint Property, SecondProperty;
        public nint Source, Reserved;
    }

    [DllImport("libX11.so.6")]
    private static extern nuint XInternAtom(nint display, string name, int onlyIfExists);

    [DllImport("libX11.so.6")]
    private static extern nuint XDefaultRootWindow(nint display);

    [DllImport("libX11.so.6")]
    private static extern int XSendEvent(nint display, nuint window, int propagate, nint mask, ref ClientMessage message);
}
#endif
