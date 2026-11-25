namespace Thetacat.BmpExtensions;

using System;
using System.Windows.Media;
using System.Windows.Media.Imaging;

public static class Gamma
{
    public static BitmapSource ApplyGamma(
        this BitmapSource source,
        double gamma)
    {
        ArgumentNullException.ThrowIfNull(source);

        if (!double.IsFinite(gamma) || gamma <= 0)
            throw new ArgumentOutOfRangeException(nameof(gamma));

        if (gamma == 1.0)
            return source;

        PixelFormat format = source.Format;

        int bitsPerChannel;
        int channelsPerPixel;
        int correctedChannels;

        if (format == PixelFormats.Gray8)
        {
            bitsPerChannel = 8;
            channelsPerPixel = 1;
            correctedChannels = 1;
        }
        else if (format == PixelFormats.Gray16)
        {
            bitsPerChannel = 16;
            channelsPerPixel = 1;
            correctedChannels = 1;
        }
        else if (format == PixelFormats.Rgb24 ||
                 format == PixelFormats.Bgr24)
        {
            bitsPerChannel = 8;
            channelsPerPixel = 3;
            correctedChannels = 3;
        }
        else if (format == PixelFormats.Bgr32 ||
                 format == PixelFormats.Bgra32)
        {
            bitsPerChannel = 8;
            channelsPerPixel = 4;
            correctedChannels = 3;
        }
        else if (format == PixelFormats.Rgb48)
        {
            bitsPerChannel = 16;
            channelsPerPixel = 3;
            correctedChannels = 3;
        }
        else if (format == PixelFormats.Rgba64)
        {
            bitsPerChannel = 16;
            channelsPerPixel = 4;
            correctedChannels = 3;
        }
        else
        {
            throw new NotSupportedException(
                $"Unsupported pixel format: {format}");
        }

        return bitsPerChannel switch
        {
            8 => ApplyGamma8(
                source, gamma,
                channelsPerPixel, correctedChannels),

            16 => ApplyGamma16(
                source, gamma,
                channelsPerPixel, correctedChannels),

            _ => throw new NotSupportedException()
        };
    }

    private static BitmapSource ApplyGamma8(
        BitmapSource source,
        double gamma,
        int channelsPerPixel,
        int correctedChannels)
    {
        int stride = checked(
            source.PixelWidth * channelsPerPixel);

        byte[] pixels = new byte[
            checked(stride * source.PixelHeight)];

        source.CopyPixels(pixels, stride, 0);

        byte[] lut = new byte[256];
        double exponent = 1.0 / gamma;

        for (int i = 0; i < lut.Length; i++)
        {
            lut[i] = (byte)Math.Round(
                255.0 * Math.Pow(i / 255.0, exponent));
        }

        for (int i = 0; i < pixels.Length; i += channelsPerPixel)
        {
            for (int c = 0; c < correctedChannels; c++)
            {
                pixels[i + c] = lut[pixels[i + c]];
            }
        }

        return CreateBitmap(source, pixels, stride);
    }

    private static BitmapSource ApplyGamma16(
        BitmapSource source,
        double gamma,
        int channelsPerPixel,
        int correctedChannels)
    {
        int stride = checked(
            source.PixelWidth * channelsPerPixel * sizeof(ushort));

        ushort[] pixels = new ushort[
            checked(stride / sizeof(ushort) * source.PixelHeight)];

        source.CopyPixels(pixels, stride, 0);

        ushort[] lut = new ushort[65536];
        double exponent = 1.0 / gamma;

        for (int i = 0; i < lut.Length; i++)
        {
            lut[i] = (ushort)Math.Round(
                65535.0 * Math.Pow(i / 65535.0, exponent));
        }

        for (int i = 0; i < pixels.Length; i += channelsPerPixel)
        {
            for (int c = 0; c < correctedChannels; c++)
            {
                pixels[i + c] = lut[pixels[i + c]];
            }
        }

        return CreateBitmap(source, pixels, stride);
    }

    private static BitmapSource CreateBitmap(
        BitmapSource source,
        Array pixels,
        int stride)
    {
        BitmapSource result = BitmapSource.Create(
            source.PixelWidth,
            source.PixelHeight,
            source.DpiX,
            source.DpiY,
            source.Format,
            source.Palette,
            pixels,
            stride);

        result.Freeze();

        return result;
    }
}