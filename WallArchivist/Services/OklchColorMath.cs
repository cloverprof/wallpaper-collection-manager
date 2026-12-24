namespace WallArchivist.Services;

internal readonly record struct OklchColor(double L, double C, double H);

/// <summary>
/// Public-domain Oklab/OKLCH color conversions (Björn Ottosson) with hue-preserving
/// binary-search sRGB gamut clamping. Zero external dependencies.
/// </summary>
internal static class OklchColorMath
{
    private const double RadToDeg = 180.0 / Math.PI;
    private const double DegToRad = Math.PI / 180.0;

    internal static double SrgbToLinear(double c)
    {
        double clamped = double.IsFinite(c) ? Math.Clamp(c, 0.0, 1.0) : 0.0;
        return clamped <= 0.04045 ? clamped / 12.92 : Math.Pow((clamped + 0.055) / 1.055, 2.4);
    }

    internal static double LinearToSrgb(double c)
    {
        double clamped = double.IsFinite(c) ? Math.Clamp(c, 0.0, 1.0) : 0.0;
        return clamped <= 0.0031308 ? clamped * 12.92 : 1.055 * Math.Pow(clamped, 1.0 / 2.4) - 0.055;
    }

    internal static double PerceptualLumaToOklabL(double perceptualLuma) =>
        Math.Cbrt(SrgbToLinear(perceptualLuma));

    internal static OklchColor RgbToOklch(RgbColor rgb) => RgbToOklch(rgb.R, rgb.G, rgb.B);

    internal static OklchColor RgbToOklch(byte red, byte green, byte blue)
    {
        double r = SrgbToLinear(red / 255.0);
        double g = SrgbToLinear(green / 255.0);
        double b = SrgbToLinear(blue / 255.0);

        double l = Math.Cbrt(0.4122214708 * r + 0.5363325363 * g + 0.0514459929 * b);
        double m = Math.Cbrt(0.2119034982 * r + 0.6806995451 * g + 0.1073969566 * b);
        double s = Math.Cbrt(0.0883024619 * r + 0.2817188376 * g + 0.6299787005 * b);

        double okL = 0.2104542553 * l + 0.7936177850 * m - 0.0040720468 * s;
        double okA = 1.9779984951 * l - 2.4285922050 * m + 0.4505937099 * s;
        double okB = 0.0259040371 * l + 0.7827717662 * m - 0.8086757660 * s;

        double c = Math.Sqrt(okA * okA + okB * okB);
        double h = c < 1e-6 ? 0.0 : Math.Atan2(okB, okA) * RadToDeg;
        if (h < 0.0) h += 360.0;
        return new OklchColor(Math.Clamp(okL, 0.0, 1.0), c, h);
    }

    internal static RgbColor OklchToRgb(OklchColor color) => OklchToRgb(color.L, color.C, color.H);

    internal static RgbColor OklchToRgb(double l, double c, double hDegrees)
    {
        double okL = double.IsFinite(l) ? Math.Clamp(l, 0.0, 1.0) : 0.0;
        double targetC = double.IsFinite(c) ? Math.Max(0.0, c) : 0.0;
        double hRad = (double.IsFinite(hDegrees) ? hDegrees : 0.0) * DegToRad;
        double cosH = Math.Cos(hRad);
        double sinH = Math.Sin(hRad);

        var (r, g, b) = OklabToLinearRgb(okL, targetC * cosH, targetC * sinH);
        if (!InGamut(r, g, b) && targetC > 0.0)
        {
            double lo = 0.0;
            double hi = targetC;
            for (int i = 0; i < 16; i++)
            {
                double mid = (lo + hi) * 0.5;
                var candidate = OklabToLinearRgb(okL, mid * cosH, mid * sinH);
                if (InGamut(candidate.R, candidate.G, candidate.B))
                {
                    lo = mid;
                    (r, g, b) = candidate;
                }
                else
                {
                    hi = mid;
                }
            }
            if (!InGamut(r, g, b))
                (r, g, b) = OklabToLinearRgb(okL, lo * cosH, lo * sinH);
        }

        return new RgbColor(
            (byte)Math.Clamp((int)Math.Round(LinearToSrgb(r) * 255.0), 0, 255),
            (byte)Math.Clamp((int)Math.Round(LinearToSrgb(g) * 255.0), 0, 255),
            (byte)Math.Clamp((int)Math.Round(LinearToSrgb(b) * 255.0), 0, 255));
    }

    private static (double R, double G, double B) OklabToLinearRgb(double okL, double okA, double okB)
    {
        double l_ = okL + 0.3963377774 * okA + 0.2158037573 * okB;
        double m_ = okL - 0.1055613458 * okA - 0.0638541728 * okB;
        double s_ = okL - 0.0894841775 * okA - 1.2914855480 * okB;

        double l = l_ * l_ * l_;
        double m = m_ * m_ * m_;
        double s = s_ * s_ * s_;

        return (
            4.0767416621 * l - 3.3077115913 * m + 0.2309699292 * s,
            -1.2684380046 * l + 2.6097574011 * m - 0.3413193965 * s,
            -0.0041960863 * l - 0.7034186147 * m + 1.7076147010 * s);
    }

    private static bool InGamut(double r, double g, double b) =>
        r >= 0.0 && r <= 1.0 && g >= 0.0 && g <= 1.0 && b >= 0.0 && b <= 1.0;
}
