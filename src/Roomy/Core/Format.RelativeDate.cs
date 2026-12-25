using Roomy.Localization;

namespace Roomy.Core;

public static partial class Format
{
    public static string Ago(DateTime when)
    {
        var d = DateTime.Now - when;
        if (d.TotalDays < 1) return S.Today;
        if (d.TotalDays < 2) return S.Yesterday;
        if (d.TotalDays < 14)
        {
            var n = (int)d.TotalDays;
            return string.Format(Loc.Plural(n, "AgoDaysOne", "AgoDaysFew", "AgoDays"), n);
        }
        if (d.TotalDays < 60)
        {
            var n = (int)(d.TotalDays / 7);
            return string.Format(Loc.Plural(n, "AgoWeeksOne", "AgoWeeksFew", "AgoWeeks"), n);
        }
        if (d.TotalDays < 365)
        {
            var n = (int)(d.TotalDays / 30);
            return string.Format(Loc.Plural(n, "AgoMonthsOne", "AgoMonthsFew", "AgoMonths"), n);
        }
        var y = (int)(d.TotalDays / 365);
        return y == 1 ? S.YearAgo : string.Format(Loc.Plural(y, "AgoYearsOne", "AgoYearsFew", "AgoYears"), y);
    }
}
