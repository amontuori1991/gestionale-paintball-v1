using System.Text.RegularExpressions;
namespace Full_Metal_Paintball_Carmagnola.Services;

public static class VoucherPhone
{
    public static string? Normalize(string? value)
    {
        var compact = Regex.Replace(value ?? "", @"[\s\p{Cf}()./\-]", "");
        if (compact.Length == 0) return null;
        if (compact.StartsWith("00")) compact = "+" + compact[2..];
        if (Regex.IsMatch(compact, @"^[0-9]+$"))
            compact = compact.Length <= 10 ? "+39" + compact : "+" + compact;
        return compact;
    }
    public static string? ChatUrl(string? value)
    {
        var phone = Normalize(value);
        return phone != null && Regex.IsMatch(phone, @"^\+[1-9][0-9]{6,14}$")
            ? "https://wa.me/" + phone[1..] : null;
    }
}
