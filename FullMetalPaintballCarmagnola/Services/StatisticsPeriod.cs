namespace Full_Metal_Paintball_Carmagnola.Services;

public record StatisticsPeriod(DateTime Month, DateTime Cutoff)
{
    public DateTime Previous => Month.AddMonths(-1);
    public DateTime Next => Month.AddMonths(1);
    public DateTime PreviousCutoff => Cutoff.AddYears(-1);
    public static StatisticsPeriod Create(int? month, int? year, DateTime today)
    {
        var m = month ?? today.Month;
        var y = year ?? today.Year;
        if (m is < 1 or > 12 || y is < 1901 or > 9998) throw new ArgumentOutOfRangeException();
        var start = new DateTime(y, m, 1, 0, 0, 0, DateTimeKind.Utc);
        var end = start.AddMonths(1).AddDays(-1);
        var cutoff = y == today.Year && m == today.Month ? DateTime.SpecifyKind(today.Date, DateTimeKind.Utc) : end;
        return new(start, cutoff);
    }
}
