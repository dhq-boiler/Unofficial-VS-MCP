using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace VsMcp.Extension.Tools;

public static partial class UiTools
{
    private static bool BlankClient(Bitmap image)
    {
        if (image == null || image.Width < 16 || image.Height < 16) return true;
        // Non-composited desktops can still render the title bar and resize border.
        int color = image.GetPixel(image.Width / 2, image.Height / 2).ToArgb();
        for (int y = Math.Min(64, image.Height / 4); y < image.Height - 12; y += 4)
            for (int x = 12; x < image.Width - 12; x += 4)
                if (image.GetPixel(x, y).ToArgb() != color) return false;
        return true;
    }

    private static Rectangle NodeBounds(JObject node)
    {
        var parts = ((string)node["bounds"])?.Split(',');
        if (parts == null || parts.Length != 4) return Rectangle.Empty;
        return new Rectangle(int.Parse(parts[0]), int.Parse(parts[1]), int.Parse(parts[2]), int.Parse(parts[3]));
    }

    private static Bitmap RenderLayout(IEnumerable<JObject> nodes)
    {
        var root = NodeBounds(nodes.First());
        if (root.Width <= 0 || root.Height <= 0) throw new InvalidOperationException();
        float scale = Math.Min(1.5f, 1160f / Math.Max(root.Width, root.Height));
        var image = new Bitmap(Math.Max(360, (int)(root.Width * scale) + 24), (int)(root.Height * scale) + 64);
        using (var g = Graphics.FromImage(image))
        using (var font = new Font("Meiryo UI", 13, GraphicsUnit.Pixel))
        using (var header = new Font("Meiryo UI", 14, FontStyle.Bold, GraphicsUnit.Pixel))
        using (var fill = new SolidBrush(Color.FromArgb(221, 237, 255)))
        using (var ink = new SolidBrush(Color.FromArgb(24, 52, 81)))
        using (var format = new StringFormat { Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = StringFormatFlags.NoWrap, LineAlignment = StringAlignment.Center })
        {
            g.Clear(Color.White);
            g.FillRectangle(ink, 0, 0, image.Width, 38);
            g.DrawString("UI Automation  /  要素の配置図（画面画像なし）", header, Brushes.White, 12, 9);
            g.SetClip(new Rectangle(0, 40, image.Width, image.Height - 40));
            foreach (var node in nodes.Skip(1))
            {
                var bounds = NodeBounds(node);
                var role = (string)node["controlType"];
                var label = (string)node["name"];
                if (string.IsNullOrEmpty(label) || bounds.Width < 12 || bounds.Height < 8) continue;
                if (role == "ControlType.Text" && string.IsNullOrEmpty((string)node["automationId"]) &&
                    nodes.Any(n => (string)n["controlType"] == "ControlType.Button" && (string)n["name"] == label && NodeBounds(n).Contains(bounds))) continue;
                var r = new RectangleF(12 + (bounds.X - root.X) * scale, 48 + (bounds.Y - root.Y) * scale,
                    bounds.Width * scale, bounds.Height * scale);
                if (role == "ControlType.Button" || role == "ControlType.Edit" || role == "ControlType.CheckBox")
                {
                    g.FillRectangle((bool)node["isEnabled"] ? fill : Brushes.WhiteSmoke, r);
                    g.DrawRectangle(Pens.SteelBlue, r.X, r.Y, r.Width, r.Height);
                    r.Inflate(-4, 0);
                }
                if (r.Width >= 50 && r.Height >= 14) g.DrawString(label, font, ink, r, format);
            }
        }
        return image;
    }
}
