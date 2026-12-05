using System.Drawing;
using System.Drawing.Text;
using System.Windows.Forms;

namespace Nowline;

internal sealed class TrayIcon : IDisposable
{
    readonly NotifyIcon _icon;
    readonly ToolStripMenuItem _lyricsItem;

    public event Action? ToggleLyrics;
    public event Action? OpenSettings;
    public event Action? Exit;

    public TrayIcon(bool light)
    {
        var menu = new ContextMenuStrip();
        _lyricsItem = new ToolStripMenuItem("歌詞パネルを表示", null, (_, _) => ToggleLyrics?.Invoke());
        menu.Items.Add(_lyricsItem);
        menu.Items.Add("設定...", null, (_, _) => OpenSettings?.Invoke());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("終了", null, (_, _) => Exit?.Invoke());

        _icon = new NotifyIcon
        {
            Text = "Nowline",
            ContextMenuStrip = menu,
            Icon = CreateIcon(light),
            Visible = true,
        };
        // 左クリックで設定を開く（右クリックはメニュー）
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) OpenSettings?.Invoke();
        };
    }

    public void SetLyricsChecked(bool value) => _lyricsItem.Checked = value;
    public void SetLyricsEnabled(bool value) => _lyricsItem.Enabled = value;

    public void SetTheme(bool light)
    {
        var old = _icon.Icon;
        _icon.Icon = CreateIcon(light);
        old?.Dispose();
    }

    /// <summary>app.ico（tools\make-icon.ps1 で作ったもの）から、今の DPI に合う大きさを取り出す。</summary>
    static Icon CreateIcon(bool light)
    {
        try
        {
            using var s = typeof(TrayIcon).Assembly.GetManifestResourceStream("app.ico");
            if (s != null) return new Icon(s, SystemInformation.SmallIconSize);
        }
        catch (Exception ex)
        {
            Log.Write("アイコンの読み込みに失敗", ex);
        }
        return CreateGlyphIcon(light);
    }

    static Icon CreateGlyphIcon(bool light)
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Transparent);
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            using var font = new Font("Segoe Fluent Icons", 22, GraphicsUnit.Pixel);
            using var brush = new SolidBrush(light ? Color.FromArgb(0x1A, 0x1A, 0x1A) : Color.White);
            using var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString("", font, brush, new RectangleF(0, 0, 32, 32), fmt);
        }
        var h = bmp.GetHicon();
        var icon = (Icon)Icon.FromHandle(h).Clone();
        Native.DestroyIcon(h);
        return icon;
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
    }
}
