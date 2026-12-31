using Universal_x86_Tuning_Utility.SuperResolution.Models;

namespace Universal_x86_Tuning_Utility.SuperResolution.Interop;

internal readonly struct MouseCoordinateMapper
{
    private readonly NativeMethods.Win32Rect _source;
    private readonly double _left;
    private readonly double _top;
    private readonly double _scaleX;
    private readonly double _scaleY;

    public MouseCoordinateMapper(MonitorDescriptor monitor, NativeMethods.Win32Rect source, bool stretchToFill)
    {
        _source = source;
        double horizontal = monitor.Width / (double)source.Width;
        double vertical = monitor.Height / (double)source.Height;
        double scale = Math.Min(horizontal, vertical);
        _scaleX = stretchToFill ? horizontal : scale;
        _scaleY = stretchToFill ? vertical : scale;
        _left = monitor.Bounds.Left + (monitor.Width - source.Width * _scaleX) * 0.5;
        _top = monitor.Bounds.Top + (monitor.Height - source.Height * _scaleY) * 0.5;
    }

    public NativeMethods.Win32Point ToSource(NativeMethods.Win32Point point) => new()
    {
        X = _source.Left + Math.Clamp((int)((point.X + 0.5 - _left) / _scaleX), 0, _source.Width - 1),
        Y = _source.Top + Math.Clamp((int)((point.Y + 0.5 - _top) / _scaleY), 0, _source.Height - 1)
    };

    public NativeMethods.Win32Point ToOutput(NativeMethods.Win32Point point) => new()
    {
        X = (int)Math.Floor(_left + (Math.Clamp(point.X, _source.Left, _source.Right - 1) - _source.Left + 0.5) * _scaleX),
        Y = (int)Math.Floor(_top + (Math.Clamp(point.Y, _source.Top, _source.Bottom - 1) - _source.Top + 0.5) * _scaleY)
    };
}
