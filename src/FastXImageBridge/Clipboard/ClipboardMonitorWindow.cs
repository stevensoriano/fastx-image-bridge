using System.ComponentModel;
using System.Runtime.InteropServices;

namespace FastXImageBridge.Clipboard;

internal sealed class ClipboardMonitorWindow : NativeWindow, IDisposable
{
    internal const int WmClipboardUpdate = 0x031D;

    private readonly int ownerThreadId;
    private bool listenerRegistered;
    private bool disposed;

    internal ClipboardMonitorWindow()
    {
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
        {
            throw new InvalidOperationException("The clipboard listener must be created on an STA thread.");
        }

        ownerThreadId = Environment.CurrentManagedThreadId;
        CreateHandle(new CreateParams
        {
            Caption = "FastXImageBridge.ClipboardMonitor",
        });

        if (!ClipboardNativeMethods.AddClipboardFormatListener(Handle))
        {
            int error = Marshal.GetLastWin32Error();
            DestroyHandle();
            throw new Win32Exception(error);
        }

        listenerRegistered = true;
    }

    internal event EventHandler? ClipboardChanged;

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        if (Environment.CurrentManagedThreadId != ownerThreadId)
        {
            throw new InvalidOperationException("The clipboard listener must be disposed on its owning STA thread.");
        }

        disposed = true;
        if (listenerRegistered)
        {
            ClipboardNativeMethods.RemoveClipboardFormatListener(Handle);
            listenerRegistered = false;
        }

        DestroyHandle();
    }

    protected override void WndProc(ref Message message)
    {
        base.WndProc(ref message);
        if (message.Msg == WmClipboardUpdate)
        {
            ClipboardChanged?.Invoke(this, EventArgs.Empty);
        }
    }
}

internal static partial class ClipboardNativeMethods
{
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
}
