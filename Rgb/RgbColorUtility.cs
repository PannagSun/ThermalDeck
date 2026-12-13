using System.Globalization;
using System.Windows.Media;

namespace ThermalDeck.Rgb;

internal static class RgbColorUtility
{
    public static Color FromHsv(double hue, double saturation, double value)
    {
        hue = ((hue % 360) + 360) % 360;
        saturation = Math.Clamp(saturation, 0, 1);
        value = Math.Clamp(value, 0, 1);

        var chroma = value * saturation;
        var section = hue / 60;
        var secondary = chroma * (1 - Math.Abs(section % 2 - 1));
        var offset = value - chroma;
        var (red, green, blue) = section switch
        {
            < 1 => (chroma, secondary, 0d),
            < 2 => (secondary, chroma, 0d),
            < 3 => (0d, chroma, secondary),
            < 4 => (0d, secondary, chroma),
            < 5 => (secondary, 0d, chroma),
            _ => (chroma, 0d, secondary)
        };

        return Color.FromRgb(ToByte(red + offset), ToByte(green + offset), ToByte(blue + offset));
    }

    public static (double Hue, double Saturation, double Value) ToHsv(Color color)
    {
        var red = color.R / 255d;
        var green = color.G / 255d;
        var blue = color.B / 255d;
        var maximum = Math.Max(red, Math.Max(green, blue));
        var minimum = Math.Min(red, Math.Min(green, blue));
        var chroma = maximum - minimum;

        var hue = chroma == 0 ? 0
            : maximum == red ? 60 * (((green - blue) / chroma) % 6)
            : maximum == green ? 60 * (((blue - red) / chroma) + 2)
            : 60 * (((red - green) / chroma) + 4);
        if (hue < 0)
        {
            hue += 360;
        }

        return (hue, maximum == 0 ? 0 : chroma / maximum, maximum);
    }

    public static bool TryParseHex(string text, out Color color)
    {
        var value = text.Trim();
        if (value.StartsWith('#'))
        {
            value = value[1..];
        }

        if (value.Length == 6 && uint.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var packed))
        {
            color = Color.FromRgb((byte)(packed >> 16), (byte)(packed >> 8), (byte)packed);
            return true;
        }

        color = Colors.Transparent;
        return false;
    }

    public static string ToHex(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";

    public static uint ToOpenRgbColor(Color color) =>
        (uint)(color.R | (color.G << 8) | (color.B << 16));

    public static Color FromOpenRgbColor(uint color) =>
        Color.FromRgb((byte)color, (byte)(color >> 8), (byte)(color >> 16));

    private static byte ToByte(double value) => (byte)Math.Round(Math.Clamp(value, 0, 1) * 255);
}
