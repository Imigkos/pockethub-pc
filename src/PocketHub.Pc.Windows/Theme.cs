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

    /// <summary>
    /// Dark title bar on Windows 10 20H1 and later. On Windows 11 the caption and border also take the page colours,
    /// so the title bar reads as part of the window. Ignored where Windows doesn't support it.
    /// </summary>
    public static void DarkTitleBar(Form form)
    {
        var on = 1;
        _ = DwmSetWindowAttribute(form.Handle, 20, ref on, sizeof(int));
        var caption = ColorRef(Background);
        _ = DwmSetWindowAttribute(form.Handle, 35, ref caption, sizeof(int));
        var text = ColorRef(Foreground);
        _ = DwmSetWindowAttribute(form.Handle, 36, ref text, sizeof(int));
        var border = ColorRef(Hairline);
        _ = DwmSetWindowAttribute(form.Handle, 34, ref border, sizeof(int));
    }

    private static int ColorRef(Color c) => c.R | c.G << 8 | c.B << 16;

    /// <summary>
    /// The app's mark: an accent tile with a dark P, readable on both light and dark taskbars. The caller owns the
    /// icon and frees its handle with Native.DestroyIcon.
    /// </summary>
    public static Icon AppIcon(int size = 32)
    {
        using var bitmap = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.Transparent);
            var tile = new Rectangle(1, 1, size - 2, size - 2);
            using (var path = Rounded(tile, size / 4))
            using (var fill = new SolidBrush(Accent))
                g.FillPath(fill, path);
            using var font = new Font("Segoe UI", size * 0.56f, FontStyle.Bold, GraphicsUnit.Pixel);
            using var ink = new SolidBrush(Background);
            using var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString("P", font, ink, new RectangleF(0, size * 0.02f, size, size), format);
        }
        return Icon.FromHandle(bitmap.GetHicon());
    }

    /// <summary>A text box drawn as a rounded field, with an accent outline while it has focus.</summary>
    public static Control Field(TextBox box) => new FieldFrame(box);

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
        BorderStyle = BorderStyle.None,
        Font = Body,
        UseSystemPasswordChar = secret,
    };

    /// <summary>A link-styled label for small secondary actions.</summary>
    public static LinkLabel Link(string text, Color? background = null) => new()
    {
        Text = text,
        AutoSize = true,
        Font = Small,
        LinkColor = Secondary,
        ActiveLinkColor = Accent,
        VisitedLinkColor = Secondary,
        LinkBehavior = LinkBehavior.HoverUnderline,
        BackColor = background ?? Color.Transparent,
        Cursor = Cursors.Hand,
        Margin = new Padding(0, 3, 14, 3),
    };
}

/// <summary>The rounded frame around a borderless text box.</summary>
internal sealed class FieldFrame : Panel
{
    private readonly TextBox _box;

    public FieldFrame(TextBox box)
    {
        _box = box;
        DoubleBuffered = true;
        Size = new Size(430, box.PreferredHeight + 14);
        Margin = new Padding(0, 2, 0, 8);
        Padding = new Padding(12, 7, 12, 7);
        box.Dock = DockStyle.Fill;
        Controls.Add(box);
        box.Enter += (_, _) => Invalidate();
        box.Leave += (_, _) => Invalidate();
        Cursor = Cursors.IBeam;
        Click += (_, _) => box.Focus();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? Theme.Surface);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var bounds = new Rectangle(0, 0, Width - 1, Height - 1);
        using var path = Theme.Rounded(bounds, 8);
        using var fill = new SolidBrush(Theme.Raised);
        g.FillPath(fill, path);
        using var pen = new Pen(_box.Focused ? Theme.Secondary : Theme.Hairline, _box.Focused ? 1.5f : 1f);
        g.DrawPath(pen, path);
    }
}

/// <summary>A rounded panel on the page background, with a small capitals heading.</summary>
internal sealed class Card : Panel
{
    private readonly string _title;

    private readonly Control _content;
    private int _minWidth = 470;
    private int _extraHeight;
    private string _badge = "";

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

    /// <summary>The height the content needs, before any stretching to line up with the other column.</summary>
    public int NaturalHeight => _content.Height + Padding.Vertical;

    /// <summary>Stretches the card so both columns end on the same line.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int ExtraHeight
    {
        get => _extraHeight;
        set
        {
            if (_extraHeight == value) return;
            _extraHeight = Math.Max(0, value);
            FitContent();
        }
    }

    /// <summary>Short text on the right of the heading, such as a count.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string Badge
    {
        get => _badge;
        set
        {
            if (_badge == value) return;
            _badge = value;
            Invalidate();
        }
    }

    private void FitContent()
    {
        var size = new Size(Math.Max(_minWidth, ContentWidth), NaturalHeight + _extraHeight);
        if (Size != size) Size = size;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var path = Theme.Rounded(new Rectangle(0, 0, Width - 1, Height - 1), Theme.Radius);
        using var fill = new SolidBrush(Theme.Surface);
        g.FillPath(fill, path);
        // Same left padding as the labels below it, so the heading and the text line up.
        TextRenderer.DrawText(g, _title, Theme.Caps, new Point(18, 14), Theme.Secondary);
        if (_badge.Length > 0)
        {
            var size = TextRenderer.MeasureText(g, _badge, Theme.Caps);
            TextRenderer.DrawText(g, _badge, Theme.Caps, new Point(Width - 18 - size.Width, 14), Theme.Muted);
        }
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

    private bool _hover;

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
        var y = (Height - TrackHeight) / 2;
        var track = new Rectangle(0, y, TrackWidth, TrackHeight);
        var trackColor = Checked ? Theme.Accent : Theme.Raised;
        if (_hover && Enabled) trackColor = ControlPaint.Light(trackColor, Checked ? 0.2f : 0.3f);
        using (var path = Theme.Rounded(track, TrackHeight / 2))
        using (var fill = new SolidBrush(trackColor))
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

/// <summary>A rounded pill with a dot and a word: the window's one-glance status.</summary>
internal sealed class StatusChip : Control
{
    private Color _dot = Theme.Muted;

    public StatusChip()
    {
        Font = Theme.Strong;
        Height = 32;
        SetStyle(ControlStyles.SupportsTransparentBackColor | ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
        BackColor = Color.Transparent;
    }

    public void SetStatus(string text, Color dot)
    {
        if (Text == text && _dot == dot) return;
        Text = text;
        _dot = dot;
        Width = TextRenderer.MeasureText(text, Font).Width + 44;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? Theme.Background);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var path = Theme.Rounded(new Rectangle(0, 0, Width - 1, Height - 1), Height / 2))
        using (var fill = new SolidBrush(Theme.Surface))
            g.FillPath(fill, path);
        using (var dot = new SolidBrush(_dot))
            g.FillEllipse(dot, 14, Height / 2 - 5, 10, 10);
        TextRenderer.DrawText(g, Text, Font, new Rectangle(30, 0, Width - 30, Height), Theme.Foreground,
            TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.SingleLine);
    }
}

/// <summary>A thin rounded bar that fills from 0 to 1, drawn only when its value changes.</summary>
internal sealed class ThinBar : Control
{
    private float _value;

    public ThinBar()
    {
        Size = new Size(300, 6);
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public float Value
    {
        get => _value;
        set
        {
            value = Math.Clamp(value, 0f, 1f);
            if (Math.Abs(_value - value) < 0.001f) return;
            _value = value;
            Invalidate();
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? Theme.Background);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var path = Theme.Rounded(new Rectangle(0, 0, Width - 1, Height - 1), Height / 2))
        using (var track = new SolidBrush(Theme.Raised))
            g.FillPath(track, path);
        var filled = (int)Math.Round((Width - 1) * _value);
        if (filled < Height) return;
        using (var path = Theme.Rounded(new Rectangle(0, 0, filled, Height - 1), Height / 2))
        using (var fill = new SolidBrush(Theme.Secondary))
            g.FillPath(fill, path);
    }
}

/// <summary>Midnight colours for the tray menu, instead of the light system menu.</summary>
internal sealed class MidnightMenuRenderer() : ToolStripProfessionalRenderer(new MidnightMenuColors())
{
    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = e.Item.Enabled ? Theme.Foreground : Theme.Muted;
        base.OnRenderItemText(e);
    }

    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
    {
        var y = e.Item.Height / 2;
        using var pen = new Pen(Theme.Hairline);
        e.Graphics.DrawLine(pen, 8, y, e.Item.Width - 8, y);
    }

    private sealed class MidnightMenuColors : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => Theme.Surface;
        public override Color ImageMarginGradientBegin => Theme.Surface;
        public override Color ImageMarginGradientMiddle => Theme.Surface;
        public override Color ImageMarginGradientEnd => Theme.Surface;
        public override Color MenuBorder => Theme.Hairline;
        public override Color MenuItemBorder => Theme.Raised;
        public override Color MenuItemSelected => Theme.Raised;
        public override Color MenuItemSelectedGradientBegin => Theme.Raised;
        public override Color MenuItemSelectedGradientEnd => Theme.Raised;
        public override Color SeparatorDark => Theme.Hairline;
        public override Color SeparatorLight => Theme.Hairline;
    }
}
