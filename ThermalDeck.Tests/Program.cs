using ThermalDeck.Rgb;

OpenRgbClient.RunProtocolSelfTest();

var red = RgbColorUtility.FromHsv(0, 1, 1);
var green = RgbColorUtility.FromHsv(120, 1, 1);
if (red.R != 255 || red.G != 0 || red.B != 0 || green.R != 0 || green.G != 255 || green.B != 0)
{
    throw new InvalidOperationException("HSV color picker coordinate conversion failed.");
}

if (!RgbColorUtility.TryParseHex("#43D9B3", out var selectedColor) ||
    RgbColorUtility.ToHex(selectedColor) != "#43D9B3" ||
    RgbColorUtility.TryParseHex("#XYZXYZ", out _))
{
    throw new InvalidOperationException("Hex color input validation failed.");
}

if (RgbColorUtility.ToOpenRgbColor(selectedColor) != 0xB3D943 ||
    RgbColorUtility.ToHex(RgbColorUtility.FromOpenRgbColor(0xC3B2A1)) != "#A1B2C3")
{
    throw new InvalidOperationException("OpenRGB RGBColor byte-order conversion failed.");
}

var hsv = RgbColorUtility.ToHsv(selectedColor);
var roundTrippedColor = RgbColorUtility.FromHsv(hsv.Hue, hsv.Saturation, hsv.Value);
if (roundTrippedColor != selectedColor)
{
    throw new InvalidOperationException("HSV picker round-trip failed.");
}

Console.WriteLine("OpenRGB ASRock GPU zone updates, RGB packing, SDK parsing, and HSV picker checks passed.");
