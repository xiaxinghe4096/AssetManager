using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;

namespace AssetManager.Core;

/// <summary>把一组图片排成一张带文件名的联系表（contact sheet）图片。</summary>
public static class ContactSheet
{
    public static int Generate(LibraryPaths paths, ThumbnailService thumbnails, IReadOnlyList<AssetItem> items,
        string outputPath, int columns = 4, int cellSize = 240)
    {
        var files = items.Where(i => !i.IsDirectory).Take(400).ToList();
        if (files.Count == 0) return 0;

        columns = Math.Clamp(columns, 1, 8);
        cellSize = Math.Clamp(cellSize, 120, 480);
        const int margin = 18;
        const int gap = 12;
        const int labelHeight = 38;
        var cellWidth = cellSize;
        var cellHeight = cellSize + labelHeight;
        var rows = (int)Math.Ceiling(files.Count / (double)columns);
        var width = margin * 2 + columns * cellWidth + (columns - 1) * gap;
        var height = margin * 2 + rows * cellHeight + (rows - 1) * gap;

        using var canvas = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(canvas);
        g.Clear(Color.FromArgb(255, 24, 27, 33));
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

        using var surfaceBrush = new SolidBrush(Color.FromArgb(255, 33, 37, 45));
        using var nameBrush = new SolidBrush(Color.FromArgb(255, 235, 238, 243));
        using var subBrush = new SolidBrush(Color.FromArgb(255, 150, 160, 175));
        using var cardFont = new Font("Microsoft YaHei UI", 10.5f, FontStyle.Regular, GraphicsUnit.Pixel);
        using var subFont = new Font("Microsoft YaHei UI", 9f, FontStyle.Regular, GraphicsUnit.Pixel);
        using var ellipsis = new StringFormat
        {
            Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = StringFormatFlags.NoWrap,
            LineAlignment = StringAlignment.Center
        };
        using var centered = new StringFormat
        {
            Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = StringFormatFlags.NoWrap,
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center
        };
        var drawn = 0;

        for (var index = 0; index < files.Count; index++)
        {
            var item = files[index];
            var col = index % columns;
            var row = index / columns;
            var x = margin + col * (cellWidth + gap);
            var y = margin + row * (cellHeight + gap);

            g.FillRectangle(surfaceBrush, x, y, cellWidth, cellHeight);

            Image? image = null;
            try
            {
                var thumbPath = thumbnails.GetThumbnail(item.RelativePath, cellSize);
                if (thumbPath is not null)
                {
                    using var fs = new FileStream(thumbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var tmp = Image.FromStream(fs, false, false);
                    image = new Bitmap(tmp);
                }
            }
            catch
            {
                image = null;
            }

            if (image is not null)
            {
                using (image)
                {
                    var scale = Math.Min((double)cellSize / image.Width, (double)cellSize / image.Height);
                    var w = Math.Max(1, (int)(image.Width * scale));
                    var h = Math.Max(1, (int)(image.Height * scale));
                    var dx = x + (cellSize - w) / 2;
                    var dy = y + (cellSize - h) / 2;
                    g.DrawImage(image, dx, dy, w, h);
                }
            }
            else
            {
                using var iconFont = new Font("Microsoft YaHei UI", Math.Max(14f, cellSize * 0.14f), FontStyle.Bold, GraphicsUnit.Pixel);
                g.DrawString(item.Extension.Length > 0 ? item.Extension.ToUpperInvariant() : "文件",
                    iconFont, subBrush, new RectangleF(x, y, cellWidth, cellSize), centered);
            }

            g.DrawString(item.Name, cardFont, nameBrush,
                new RectangleF(x + 8, y + cellSize + 3, cellWidth - 16, 19), ellipsis);
            g.DrawString($"{item.Extension.ToUpperInvariant()} · {FormatSize(item.Size)}", subFont, subBrush,
                new RectangleF(x + 8, y + cellSize + 21, cellWidth - 16, 15), ellipsis);
            drawn++;
        }

        var dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var extension = Path.GetExtension(outputPath).ToLowerInvariant();
        var format = extension is ".jpg" or ".jpeg"
            ? ImageFormat.Jpeg
            : extension == ".webp" ? ImageFormat.Png : ImageFormat.Png;
        canvas.Save(outputPath, format);
        return drawn;
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double value = bytes;
        string[] units = { "KB", "MB", "GB", "TB" };
        var index = -1;
        do
        {
            value /= 1024;
            index++;
        } while (value >= 1024 && index < units.Length - 1);
        return $"{value:0.##} {units[index]}";
    }
}
