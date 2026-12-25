using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using AuroraMail.Data;

namespace AuroraMail.Helpers;

/// <summary>Iniciales, colores de avatar e iconos dibujados (avatar de notificación, icono de bandeja con contador).</summary>
public static class AvatarHelper
{
    private static readonly string[] Palette =
    {
        "#8B9CFF", "#F28B82", "#FDD663", "#81C995", "#78D9EC", "#C58AF9", "#FCAD70", "#FF8BCB", "#A8C7FA", "#6DD58C"
    };

    public static string Initials(string name, string address)
    {
        var src = string.IsNullOrWhiteSpace(name) ? address : name;
        src = src.Trim().Trim('"', '\'');
        if (src.Length == 0) return "?";
        var parts = src.Split(new[] { ' ', '.', '_', '-', '@' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2 && !src.Contains('@')) return (char.ToUpper(parts[0][0]).ToString() + char.ToUpper(parts[1][0]));
        return char.ToUpper(parts.Length > 0 ? parts[0][0] : src[0]).ToString();
    }

    public static string ColorFor(string key)
    {
        if (string.IsNullOrEmpty(key)) return Palette[0];
        int h = 0;
        foreach (var c in key.ToLowerInvariant()) h = unchecked(h * 31 + c);
        return Palette[Math.Abs(h % Palette.Length)];
    }

    public static Color ParseColor(string hex)
    {
        hex = hex.TrimStart('#');
        if (hex.Length == 6) hex = "FF" + hex;
        var v = Convert.ToUInt32(hex, 16);
        return Color.FromArgb((int)(v >> 24), (int)((v >> 16) & 0xFF), (int)((v >> 8) & 0xFF), (int)(v & 0xFF));
    }

    /// <summary>PNG circular con iniciales para el logo de la notificación.</summary>
    public static string RenderAvatarPng(string name, string address)
    {
        Directory.CreateDirectory(AppPaths.AvatarDir);
        var initials = Initials(name, address);
        var color = ColorFor(address);
        var path = Path.Combine(AppPaths.AvatarDir, $"{initials}_{color.TrimStart('#')}.png");
        if (File.Exists(path)) return path;
        using var bmp = new Bitmap(96, 96);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.Transparent);
            using var b = new SolidBrush(ParseColor(color));
            g.FillEllipse(b, 0, 0, 95, 95);
            using var f = new Font("Segoe UI Semibold", initials.Length > 1 ? 32 : 40, FontStyle.Bold, GraphicsUnit.Pixel);
            var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString(initials, f, new SolidBrush(Color.FromArgb(255, 15, 17, 21)), new RectangleF(0, 2, 96, 96), sf);
        }
        bmp.Save(path, ImageFormat.Png);
        return path;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    /// <summary>Icono de la app con el número de no leídos dibujado encima (bandeja del sistema).</summary>
    public static Icon RenderTrayIcon(int unread, bool offline)
    {
        var icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "aurora.ico");
        using var baseIcon = new Icon(icoPath, 32, 32);
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            using (var b = baseIcon.ToBitmap())
            {
                if (offline)
                {
                    var cm = new ColorMatrix(new[]
                    {
                        new float[] { .3f, .3f, .3f, 0, 0 }, new float[] { .59f, .59f, .59f, 0, 0 },
                        new float[] { .11f, .11f, .11f, 0, 0 }, new float[] { 0, 0, 0, 1, 0 }, new float[] { 0, 0, 0, 0, 1 }
                    });
                    using var ia = new ImageAttributes();
                    ia.SetColorMatrix(cm);
                    g.DrawImage(b, new Rectangle(0, 0, 32, 32), 0, 0, 32, 32, GraphicsUnit.Pixel, ia);
                }
                else g.DrawImage(b, 0, 0, 32, 32);
            }
            if (unread > 0)
            {
                var text = unread > 99 ? "99+" : unread.ToString();
                float w = text.Length switch { 1 => 18, 2 => 22, _ => 28 };
                var rect = new RectangleF(32 - w, 32 - 18, w, 18);
                using var path = RoundRect(rect, 9);
                g.FillPath(new SolidBrush(Color.FromArgb(255, 232, 64, 64)), path);
                g.DrawPath(new Pen(Color.White, 1.5f), path);
                using var f = new Font("Segoe UI", text.Length > 2 ? 10 : 12, FontStyle.Bold, GraphicsUnit.Pixel);
                var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                g.DrawString(text, f, Brushes.White, new RectangleF(rect.X, rect.Y + 1, rect.Width, rect.Height), sf);
            }
        }
        var h = bmp.GetHicon();
        var icon = (Icon)Icon.FromHandle(h).Clone();
        DestroyIcon(h);
        return icon;
    }

    /// <summary>Pequeño círculo rojo para superponer en el icono de la barra de tareas.</summary>
    public static Icon? RenderOverlayIcon(int unread)
    {
        if (unread <= 0) return null;
        using var bmp = new Bitmap(16, 16);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.FillEllipse(new SolidBrush(Color.FromArgb(255, 232, 64, 64)), 0, 0, 15, 15);
            var text = unread > 9 ? "9+" : unread.ToString();
            using var f = new Font("Segoe UI", text.Length > 1 ? 8 : 10, FontStyle.Bold, GraphicsUnit.Pixel);
            var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString(text, f, Brushes.White, new RectangleF(0, 1, 16, 16), sf);
        }
        var h = bmp.GetHicon();
        var icon = (Icon)Icon.FromHandle(h).Clone();
        DestroyIcon(h);
        return icon;
    }

    private static GraphicsPath RoundRect(RectangleF r, float rad)
    {
        var p = new GraphicsPath();
        float d = rad * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}
