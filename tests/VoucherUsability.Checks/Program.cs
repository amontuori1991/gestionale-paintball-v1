using Full_Metal_Paintball_Carmagnola.Models;
using Full_Metal_Paintball_Carmagnola.Services;
void Check(bool ok) { if (!ok) throw new Exception("Voucher usability regression"); }
foreach (var phone in new[] { "+39 346 123-4567", "0039 (346) 1234567", "3461234567", "393461234567", "\u200e+39 346 1234567" })
{
    var m = new GiftVoucherInput { Phone = phone };
    Check(m.Phone == "+393461234567");
    Check(VoucherPhone.ChatUrl(m.Phone) == "https://wa.me/393461234567");
}
Check(VoucherPhone.ChatUrl("+44 7700 900123") == "https://wa.me/447700900123");
Check(VoucherPhone.ChatUrl("not-a-number") == null);
Check(VoucherPhone.Normalize(" ") == null);
Check(new GiftVoucherInput().People == 1);
var prices = new PricingCatalog { Entries = new()
{
    new() { Code = PricingEntryCodes.AdultStandard90Minutes, Listino2Price = 25 },
    new() { Code = PricingEntryCodes.Kids90Minutes, Listino2Price = 20 },
    new() { Code = PricingEntryCodes.RabbitSingle, Listino2Price = 10 }
} };
var single = new GiftVoucherInput();
Check(GiftVoucherPricing.Calculate(single, prices) == 25);
single.People = 3;
Check(GiftVoucherPricing.Calculate(single, prices) == 75);
single.Type = "Kids"; single.People = 1; single.Rabbit = 1;
Check(GiftVoucherPricing.Calculate(single, prices) == 30);
var original = new GiftVoucherInput { Buyer = "Buyer", Phone = "+393461234567", Recipient = "Recipient",
    From = "Old sender", Dedication = "Old message", People = 8, Unlimited = true, Rabbit = 2,
    IssuedOn = new DateOnly(2020, 1, 1), PricingSnapshot = new PricingCatalog(), Amount = 200 };
var copy = original.Duplicate();
Check(copy.Buyer == original.Buyer && copy.Phone == original.Phone && copy.People == 8);
Check(copy.Recipient == "" && copy.From == null && copy.Dedication == null);
Check(copy.PricingSnapshot == null && copy.Amount == 0 && copy.IssuedOn == GiftVoucher.Today);
Check(copy.Unlimited && copy.Rabbit == 2 && original.Recipient == "Recipient");
original.Mode = "amount";
Check(original.Duplicate().Amount == 200);
Console.WriteLine("PASS: phone normalization, WhatsApp, default participant and clean duplication");
