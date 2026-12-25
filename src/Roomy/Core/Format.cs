using System.Globalization;

namespace Roomy.Core;

public static partial class Format
{
    static readonly string[] Units = ["B", "KB", "MB", "GB", "TB"];
    static readonly string[] RussianUnits = ["Б", "КБ", "МБ", "ГБ", "ТБ"];

    public static string Bytes(long bytes)
    {
        var units = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ru" ? RussianUnits : Units;
        if (bytes <= 0) return $"0 {units[0]}";
        double v = bytes;
        int i = 0;
        // Step up at 1023.5, not 1024: anything that would round to "1024" reads as the next unit (1 GB, not 1024 MB).
        while (v >= 1023.5 && i < Units.Length - 1) { v /= 1024; i++; }
        string n = i == 0 || v >= 100 ? v.ToString("0") : v >= 10 ? v.ToString("0.#") : v.ToString("0.##");
        return $"{n} {units[i]}";
    }
}
