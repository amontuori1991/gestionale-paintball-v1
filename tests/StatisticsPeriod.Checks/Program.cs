using Full_Metal_Paintball_Carmagnola.Services;
void Check(bool ok) { if (!ok) throw new Exception("Period regression"); }
var today = new DateTime(2026, 12, 28);
var december = StatisticsPeriod.Create(12, 2026, today);
Check(december.Next == new DateTime(2027, 1, 1));
var january = StatisticsPeriod.Create(1, 2027, today);
Check(january.Previous == new DateTime(2026, 12, 1));
Check(january.Cutoff == new DateTime(2027, 1, 31));
Check(january.PreviousCutoff == new DateTime(2026, 1, 31));
Check(december.Cutoff == today);
Check(StatisticsPeriod.Create(null, null, today).Month == december.Month);
var leap = StatisticsPeriod.Create(2, 2028, today);
Check(leap.Cutoff.Day == 29 && leap.PreviousCutoff.Day == 28);
foreach (var month in new[] { 0, 13 })
{
    try { StatisticsPeriod.Create(month, 2026, today); throw new Exception("Invalid month accepted"); }
    catch (ArgumentOutOfRangeException) { }
}
Console.WriteLine("PASS: year rollover both directions, future cutoffs, defaults, leap year and invalid months");
