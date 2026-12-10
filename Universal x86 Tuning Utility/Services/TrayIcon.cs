using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Universal_x86_Tuning_Utility.Services;

internal sealed class TrayIcon : IDisposable
{
    private const int AddIcon = 0, ModifyIcon = 1, DeleteIcon = 2;
    private const int MessageFlag = 1, IconFlag = 2, TipFlag = 4;
    private const int LeftButtonUp = 0x0202, RightButtonUp = 0x0205;
    private const int CallbackMessage = 0x8000 + 271;
    private readonly int _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
    private readonly HwndSource _source;
    private readonly Icon _icon;
    private readonly DispatcherTimer _retry;
    private readonly Action _leftClick;
    private readonly Action _rightClick;
    private IconData _data;
    public bool IsRegistered { get; private set; }
    public event Action? RegistrationChanged;

    public TrayIcon(HwndSource source, Action leftClick, Action rightClick)
    {
        _source = source;
        _leftClick = leftClick;
        _rightClick = rightClick;
        _icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? (Icon)SystemIcons.Application.Clone();
        _data = new IconData
        {
            Size = Marshal.SizeOf<IconData>(),
            Window = source.Handle,
            Id = 1,
            Message = CallbackMessage,
            Icon = _icon.Handle,
            Tip = "Universal x86 Tuning Utility"
        };

        _retry = new DispatcherTimer(DispatcherPriority.Background, source.Dispatcher);
        _retry.Tick += CheckRegistration;
        source.AddHook(WindowMessage);
        Refresh();
        _retry.Start();
    }

    private void CheckRegistration(object? sender, EventArgs e) => Refresh();

    private void Refresh()
    {
        _data.Flags = 0;
        bool registered = Shell_NotifyIcon(ModifyIcon, ref _data);
        if (!registered)
        {
            _data.Flags = MessageFlag | IconFlag | TipFlag;
            registered = Shell_NotifyIcon(AddIcon, ref _data);
        }
        _retry.Interval = TimeSpan.FromSeconds(registered ? 60 : 5);
        if (registered == IsRegistered) return;
        IsRegistered = registered;
        RegistrationChanged?.Invoke();
    }

    private IntPtr WindowMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == _taskbarCreated && message != 0)
            Refresh();
        else if (message == CallbackMessage && wParam == _data.Id)
        {
            if (lParam == LeftButtonUp) _leftClick();
            if (lParam == RightButtonUp) _rightClick();
            handled = true;
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        _retry.Stop();
        _source.RemoveHook(WindowMessage);
        Shell_NotifyIcon(DeleteIcon, ref _data);
        _icon.Dispose();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct IconData
    {
        public int Size;
        public IntPtr Window;
        public int Id;
        public int Flags;
        public int Message;
        public IntPtr Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string Tip;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(int action, ref IconData data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegisterWindowMessage(string name);
}
