using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace PocketHub.Pc.Windows;

/// <summary>
/// PocketHub's Midnight theme (the handheld's default) for WinForms. Plain painted controls, no animation and no
/// timers of their own, so the window costs nothing while it sits in the tray.
/// </summary>
internal static partial class Theme
{
    public static readonly Color Background = Color.FromArgb(0x0A, 0x11, 0x18);
    public static readonly Color Surface = Color.FromArgb(0x18, 0x25, 0x2E);
    public static readonly Color Raised = Color.FromArgb(0x26, 0x33, 0x3B);
    public static readonly Color Hairline = Color.FromArgb(0x2C, 0x38, 0x41);
    public static readonly Color Accent = Color.FromArgb(0xD3, 0xF7, 0x79);
    public static readonly Color Secondary = Color.FromArgb(0x6F, 0xD8, 0xC4);
    public static readonly Color Glow = Color.FromArgb(0x24, 0x75, 0x69);
    public static readonly Color Foreground = Color.FromArgb(0xF2, 0xF4, 0xF7);
    public static readonly Color Muted = Color.FromArgb(0xAD, 0xB8, 0xCA);
    public static readonly Color Warning = Color.FromArgb(0xFF, 0xAA, 0x88);

    public static readonly Font Body = new("Segoe UI", 10f);
    public static readonly Font Small = new("Segoe UI", 9f);
    public static readonly Font Strong = new("Segoe UI Semibold", 10f);
    public static readonly Font Caps = new("Segoe UI Semibold", 8.5f);
    public static readonly Font Title = new("Segoe UI Semibold", 18f);

    public const int Radius = 14;

    public static GraphicsPath Rounded(Rectangle r, int radius)
    {
        var path = new GraphicsPath();
        var d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        if (d <= 0)
        {
            path.AddRectangle(r);
            return path;
        }
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    /// <summary>Dark title bar on Windows 10 20H1 and later; ignored elsewhere.</summary>
    public static void DarkTitleBar(Form form)
    {
        var on = 1;
        _ = DwmSetWindowAttribute(form.Handle, 20, ref on, sizeof(int));
    }

    public static Label Text(string text = "", Font? font = null, Color? color = null) => new()
    {
        Text = text,
        AutoSize = true,
        Font = font ?? Body,
        ForeColor = color ?? Foreground,
        BackColor = Color.Transparent,
        Margin = new Padding(0, 3, 0, 3),
        MaximumSize = new Size(430, 0),
    };

    public static TextBox Input(bool secret = false) => new()
    {
        BackColor = Raised,
        ForeColor = Foreground,
        BorderStyle = BorderStyle.FixedSingle,
        Font = Body,
        Width = 430,
        UseSystemPasswordChar = secret,
        Margin = new Padding(0, 2, 0, 6),
    };
}

/// <summary>A rounded panel on the page background, with a small capitals heading.</summary>
internal sealed class Card : Panel
{
    private readonly string _title;

    private readonly Control _content;
    private int _minWidth = 470;

    public Card(string title, Control content)
    {
        _title = title.ToUpperInvariant();
        _content = content;
        DoubleBuffered = true;
        BackColor = Theme.Background;
        Padding = new Padding(18, 38, 18, 16);
        Margin = new Padding(0, 0, 0, 12);
        content.BackColor = Theme.Surface;
        content.Location = new Point(Padding.Left, Padding.Top);
        Controls.Add(content);
        // Sized by hand from the content, so the rounded corners always show, also after rows appear or hide.
        content.SizeChanged += (_, _) => FitContent();
        FitContent();
    }

    /// <summary>Lets cards in one column share a width.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int MinWidth
    {
        get => _minWidth;
        set
        {
            _minWidth = value;
            FitContent();
        }
    }

    public int ContentWidth => _content.Width + Padding.Horizontal;

    private void FitContent()
    {
        Size = new Size(Math.Max(_minWidth, ContentWidth), _content.Height + Padding.Vertical);
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var path = Theme.Rounded(new Rectangle(0, 0, Width - 1, Height - 1), Theme.Radius);
        using var fill = new SolidBrush(Theme.Surface);
        g.FillPath(fill, path);
        TextRenderer.DrawText(g, _title, Theme.Caps, new Point(18, 14), Theme.Secondary, TextFormatFlags.NoPadding);
    }
}

/// <summary>A flat rounded button. Primary buttons fill with the accent, like the handheld's main action.</summary>
internal sealed class PillButton : Button
{
    private bool _hover;

    public PillButton(string text, bool primary = false)
    {
        Text = text;
        Primary = primary;
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        Font = Theme.Strong;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(12, 5, 12, 5);
        Margin = new Padding(0, 4, 8, 4);
        Cursor = Cursors.Hand;
        SetStyle(ControlStyles.SupportsTransparentBackColor | ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);
        BackColor = Color.Transparent;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool Primary { get; set; }

    /// <summary>Marks the current choice in a row of options.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool Selected
    {
        get => _selected;
        set
        {
            _selected = value;
            Invalidate();
        }
    }
    private bool _selected;

    protected override void OnMouseEnter(EventArgs e)
    {
        _hover = true;
        Invalidate();
        base.OnMouseEnter(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        _hover = false;
        Invalidate();
        base.OnMouseLeave(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? Theme.Surface);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var fillColor = !Enabled ? Theme.Raised
            : Primary || Selected ? (_hover ? ControlPaint.Light(Theme.Accent, 0.2f) : Theme.Accent)
            : _hover ? ControlPaint.Light(Theme.Raised, 0.3f) : Theme.Raised;
        var textColor = !Enabled ? Theme.Muted : Primary || Selected ? Theme.Background : Theme.Foreground;
        using var path = Theme.Rounded(new Rectangle(0, 0, Width - 1, Height - 1), Height / 2);
        using var fill = new SolidBrush(fillColor);
        g.FillPath(fill, path);
        if (Focused && ShowFocusCues)
        {
            using var ring = new Pen(Theme.Secondary, 1.5f);
            g.DrawPath(ring, path);
        }
        TextRenderer.DrawText(g, Text, Font, ClientRectangle, textColor,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
    }
}

/// <summary>An on/off switch with its label, drawn instead of a check box.</summary>
internal sealed class Toggle : CheckBox
{
    private const int TrackWidth = 38;
    private const int TrackHeight = 20;

    public Toggle(string text)
    {
        Text = text;
        Font = Theme.Body;
        ForeColor = Theme.Foreground;
        AutoSize = false;
        Height = 30;
        Width = 430;
        Cursor = Cursors.Hand;
        Margin = new Padding(0, 2, 0, 2);
        SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? Theme.Surface);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var y = (Height - TrackHeight) / 2;
        var track = new Rectangle(0, y, TrackWidth, TrackHeight);
        using (var path = Theme.Rounded(track, TrackHeight / 2))
        using (var fill = new SolidBrush(Checked ? Theme.Accent : Theme.Raised))
            g.FillPath(fill, path);
        var knob = Checked
            ? new Rectangle(track.Right - TrackHeight + 3, y + 3, TrackHeight - 6, TrackHeight - 6)
            : new Rectangle(track.X + 3, y + 3, TrackHeight - 6, TrackHeight - 6);
        using (var knobBrush = new SolidBrush(Checked ? Theme.Background : Theme.Muted))
            g.FillEllipse(knobBrush, knob);
        if (Focused && ShowFocusCues)
        {
            using var ring = new Pen(Theme.Secondary, 1.5f);
            using var path = Theme.Rounded(Rectangle.Inflate(track, 2, 2), TrackHeight / 2 + 2);
            g.DrawPath(ring, path);
        }
        TextRenderer.DrawText(g, Text, Font, new Rectangle(TrackWidth + 12, 0, Width - TrackWidth - 12, Height),
            Enabled ? ForeColor : Theme.Muted, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
    }
}

/// <summary>A small coloured dot that says good, waiting or bad at a glance.</summary>
internal sealed class StatusDot : Control
{
    private Color _color = Theme.Muted;

    public StatusDot()
    {
        Size = new Size(12, 12);
        Margin = new Padding(0, 9, 8, 0);
        SetStyle(ControlStyles.SupportsTransparentBackColor | ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
        BackColor = Color.Transparent;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color DotColor
    {
        get => _color;
        set
        {
            if (_color == value) return;
            _color = value;
            Invalidate();
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var brush = new SolidBrush(_color);
        e.Graphics.FillEllipse(brush, 1, 1, Width - 3, Height - 3);
    }
}
