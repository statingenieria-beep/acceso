using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using StatPorteria.Core.Common;

namespace StatPorteria.App;

/// <summary>Convierte una foto JPG o PNG en un JPG pequeño, con la orientación corregida.</summary>
internal static class FotoPreparada
{
    private const long MaxInputBytes = 20 * 1024 * 1024;
    private const long MaxPixels = 24_000_000;
    private const int MaxSide = 1280;

    public static byte[] Desde(string path)
    {
        var info = new FileInfo(path);
        if (info.Length > MaxInputBytes)
            throw new ValidationException("La foto supera 20 MB. Usa una copia más pequeña.");

        var bytes = File.ReadAllBytes(path);
        var isJpg = bytes.Length > 3 && bytes[0] == 0xFF && bytes[1] == 0xD8;
        var isPng = bytes.Length > 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47;
        if (!isJpg && !isPng)
            throw new ValidationException("La foto no es un JPG o PNG válido.");

        using var ms = new MemoryStream(bytes);
        Image image;
        try { image = Image.FromStream(ms, useEmbeddedColorManagement: false, validateImageData: true); }
        catch (ArgumentException) { throw new ValidationException("La foto no es un JPG o PNG válido."); }

        using (image)
        {
            if ((long)image.Width * image.Height > MaxPixels)
                throw new ValidationException("La foto es demasiado grande. Usa una imagen de hasta 24 megapíxeles.");
            Orientar(image);
            return AJpg(image);
        }
    }

    /// <summary>Reduce y codifica como JPG una imagen ya cargada (por ejemplo, un cuadro de la cámara).</summary>
    public static byte[] AJpg(Image image)
    {
        var scale = Math.Min(1.0, (double)MaxSide / Math.Max(image.Width, image.Height));
        var w = Math.Max(1, (int)Math.Round(image.Width * scale));
        var h = Math.Max(1, (int)Math.Round(image.Height * scale));

        using var bmp = new Bitmap(w, h, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.White);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.DrawImage(image, new Rectangle(0, 0, w, h));
        }

        var codec = ImageCodecInfo.GetImageEncoders().First(e => e.FormatID == ImageFormat.Jpeg.Guid);
        using var quality = new EncoderParameters(1);
        quality.Param[0] = new EncoderParameter(Encoder.Quality, 82L);
        using var output = new MemoryStream();
        bmp.Save(output, codec, quality);
        return output.ToArray();
    }

    private static void Orientar(Image image)
    {
        const int OrientationId = 0x0112;
        if (!image.PropertyIdList.Contains(OrientationId)) return;
        var value = image.GetPropertyItem(OrientationId)?.Value;
        if (value is null || value.Length == 0) return;
        var flip = value[0] switch
        {
            2 => RotateFlipType.RotateNoneFlipX,
            3 => RotateFlipType.Rotate180FlipNone,
            4 => RotateFlipType.Rotate180FlipX,
            5 => RotateFlipType.Rotate90FlipX,
            6 => RotateFlipType.Rotate90FlipNone,
            7 => RotateFlipType.Rotate270FlipX,
            8 => RotateFlipType.Rotate270FlipNone,
            _ => RotateFlipType.RotateNoneFlipNone,
        };
        if (flip != RotateFlipType.RotateNoneFlipNone) image.RotateFlip(flip);
    }
}
