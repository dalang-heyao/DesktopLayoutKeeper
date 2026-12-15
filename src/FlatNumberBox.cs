using System.ComponentModel;
using System.Drawing.Drawing2D;

namespace DesktopLayoutKeeper;

/// <summary>
/// 轻量数字输入框：圆角细边框 + 右侧上下箭头，替代 Win32 观感的 NumericUpDown，
/// 让它和旁边的复选框/标签在同一水平线上。支持点击箭头、滚轮、↑↓ 键、直接输入数字。
/// </summary>
public sealed class FlatNumberBox : Control
{
    private static readonly Color BorderIdle = Color.FromArgb(213, 219, 229);
    private static readonly Color BorderFocus = Color.FromArgb(59, 130, 246);
    private static readonly Color InkColor = Color.FromArgb(31, 41, 55);
    private static readonly Color ArrowIdle = Color.FromArgb(120, 128, 140);
    private static readonly Color ArrowHot = Color.FromArgb(37, 99, 235);
    private static readonly Color DisabledColor = Color.FromArgb(160, 166, 176);

    private readonly System.Windows.Forms.Timer _blink = new() { Interval = 530 };
    private int _min = 0, _max = 100, _increment = 1, _value;
    private bool _hotUp, _hotDown;
    private bool _editing;
    private string _buffer = "";
    private bool _caretOn = true;

    public event EventHandler? ValueChanged;

    public FlatNumberBox()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.Selectable | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.White;
        Cursor = Cursors.IBeam;
        _blink.Tick += (_, _) => { _caretOn = !_caretOn; Invalidate(); };
    }

    [Browsable(false)]
    public int Minimum
    {
        get => _min;
        set { _min = value; if (_max < _min) _max = _min; SetValueCore(Math.Clamp(_value, _min, _max), raiseEvent: false); Invalidate(); }
    }

    [Browsable(false)]
    public int Maximum
    {
        get => _max;
        set { _max = Math.Max(value, _min); SetValueCore(Math.Clamp(_value, _min, _max), raiseEvent: false); Invalidate(); }
    }

    [Browsable(false)]
    public int Increment { get => _increment; set => _increment = Math.Max(1, value); }

    [Browsable(false)]
    public int Value
    {
        get => _value;
        set
        {
            EndEdit(commit: false);
            SetValueCore(Math.Clamp(value, _min, _max), raiseEvent: true);
        }
    }

    private void SetValueCore(int v, bool raiseEvent)
    {
        if (v == _value) return;
        _value = v;
        Invalidate();
        if (raiseEvent) ValueChanged?.Invoke(this, EventArgs.Empty);
    }

    private void Step(int delta)
    {
        EndEdit(commit: true);
        var next = Math.Clamp(delta > 0 ? _value + _increment : _value - _increment, _min, _max);
        SetValueCore(next, raiseEvent: true);
    }

    private bool InArrows(int x) => x >= Width - 20;

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        bool up = InArrows(e.X) && e.Y < Height / 2;
        bool down = InArrows(e.X) && e.Y >= Height / 2;
        if (up != _hotUp || down != _hotDown)
        {
            _hotUp = up; _hotDown = down;
            Cursor = InArrows(e.X) ? Cursors.Hand : Cursors.IBeam;
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hotUp || _hotDown) { _hotUp = _hotDown = false; Cursor = Cursors.IBeam; Invalidate(); }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        Focus();
        if (InArrows(e.X))
        {
            if (e.Y < Height / 2) Step(+1); else Step(-1);
            return;
        }
        BeginEdit();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (!Focused) { Focus(); }
        Step(e.Delta > 0 ? +1 : -1);
    }

    protected override bool IsInputKey(Keys keyData) =>
        keyData is Keys.Up or Keys.Down or Keys.Left or Keys.Right;

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        switch (e.KeyCode)
        {
            case Keys.Up: Step(+1); e.Handled = true; return;
            case Keys.Down: Step(-1); e.Handled = true; return;
            case Keys.Enter:
                EndEdit(commit: true);
                e.Handled = e.SuppressKeyPress = true;
                return;
            case Keys.Escape:
                EndEdit(commit: false);
                e.Handled = e.SuppressKeyPress = true;
                return;
            case Keys.Back:
                if (_editing && _buffer.Length > 0) { _buffer = _buffer[..^1]; ResetCaret(); }
                e.Handled = true;
                return;
        }
        if (e.KeyCode is >= Keys.D0 and <= Keys.D9)
        {
            if (!_editing) BeginEdit(replaceBuffer: true);
            if (_buffer.Length < 4) { _buffer += (char)('0' + (e.KeyCode - Keys.D0)); ResetCaret(); }
            e.Handled = true;
        }
        else if (e.KeyCode is >= Keys.NumPad0 and <= Keys.NumPad9)
        {
            if (!_editing) BeginEdit(replaceBuffer: true);
            if (_buffer.Length < 4) { _buffer += (char)('0' + (e.KeyCode - Keys.NumPad0)); ResetCaret(); }
            e.Handled = true;
        }
    }

    protected override void OnGotFocus(EventArgs e)
    {
        base.OnGotFocus(e);
        Invalidate();
    }

    protected override void OnLostFocus(EventArgs e)
    {
        base.OnLostFocus(e);
        EndEdit(commit: true);
    }

    private void BeginEdit(bool replaceBuffer = true)
    {
        if (replaceBuffer) _buffer = "";
        _editing = true;
        ResetCaret();
        _blink.Start();
    }

    private void ResetCaret()
    {
        _caretOn = true;
        Invalidate();
    }

    private void EndEdit(bool commit)
    {
        _blink.Stop();
        if (!_editing) return;
        _editing = false;
        bool changed = false;
        if (commit && _buffer.Length > 0 && int.TryParse(_buffer, out int parsed))
        {
            int clamped = Math.Clamp(parsed, _min, _max);
            if (clamped != _value) changed = true;
            _value = clamped;
        }
        _buffer = "";
        _caretOn = true;
        Invalidate();
        if (changed) ValueChanged?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnEnabledChanged(EventArgs e)
    {
        base.OnEnabledChanged(e);
        Invalidate();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _blink.Dispose();
        base.Dispose(disposing);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(BackColor);

        var rect = new Rectangle(0, 0, Width - 1, Height - 1);
        using (var path = RoundRect(rect, 4))
        using (var pen = new Pen(Focused ? BorderFocus : BorderIdle, 1f))
            g.DrawPath(pen, path);

        string text = _editing ? _buffer : _value.ToString();
        var textRect = new Rectangle(9, 0, Width - 9 - 20, Height);
        TextRenderer.DrawText(g, text, Font, textRect, Enabled ? InkColor : DisabledColor,
            TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);

        if (_editing && _caretOn)
        {
            var size = TextRenderer.MeasureText(g, text.Length > 0 ? text : "0", Font,
                new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            int cx = 9 + size.Width + 1;
            int cy = (Height - size.Height) / 2;
            using var caretPen = new Pen(InkColor, 1f);
            g.DrawLine(caretPen, cx, cy + 1, cx, cy + size.Height - 1);
        }

        // 右侧上下箭头（细线条，非旧式按钮）
        int ax = Width - 10;
        int mid = Height / 2;
        using (var upPen = new Pen(Enabled ? (_hotUp ? ArrowHot : ArrowIdle) : DisabledColor, 1.5f)
               { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
        using (var dnPen = new Pen(Enabled ? (_hotDown ? ArrowHot : ArrowIdle) : DisabledColor, 1.5f)
               { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
        {
            g.DrawLines(upPen, new[] { new Point(ax - 3, mid - 3), new Point(ax, mid - 6), new Point(ax + 3, mid - 3) });
            g.DrawLines(dnPen, new[] { new Point(ax - 3, mid + 3), new Point(ax, mid + 6), new Point(ax + 3, mid + 3) });
        }
    }

    private static GraphicsPath RoundRect(Rectangle r, int radius)
    {
        int d = radius * 2;
        var p = new GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}
