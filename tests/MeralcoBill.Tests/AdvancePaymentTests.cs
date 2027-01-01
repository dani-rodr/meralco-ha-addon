using MeralcoBill.Meralco;
using MeralcoBill.Polling;

namespace MeralcoBill.Tests;

public class AdvancePaymentTests
{
    private readonly string _path = Helpers.TempFile("payments.json");
    private readonly AdvancePayments _payments;

    public AdvancePaymentTests()
    {
        _payments = new AdvancePayments(_path);
        _payments.Add(5000m, new DateOnly(2026, 4, 1));
    }

    private static BillPdf Bill(decimal cost, decimal credits) => new()
    {
        BillDate = new DateOnly(2026, 4, 15),
        AmountToPay = cost - credits,
        Charges = new Dictionary<string, decimal> { ["generation"] = cost, ["applied_credits"] = -credits },
    };

    [Fact]
    public void A_credit_balance_confirms_the_payment_once()
    {
        Assert.Null(_payments.OnAmountDue(0));
        Assert.Equal("Meralco shows a credit balance of ₱5,000.00.", _payments.OnAmountDue(-5000m));
        Assert.Null(_payments.OnAmountDue(-5000m));
        Assert.True(new AdvancePayments(_path).All.Single().Received); // also after a restart
        Assert.Equal(5000m, _payments.Left);
    }

    [Fact]
    public void A_bill_uses_the_payment_up()
    {
        Assert.Equal("₱5,000.00 of it was taken off the April 2026 bill.", _payments.OnBill(Bill(6000m, 5000m)));
        Assert.Equal((0m, true, "April 2026"), (_payments.Left, _payments.All[0].Received, _payments.All[0].UsedOn));
        Assert.Null(_payments.OnBill(Bill(6000m, 0m)));
    }

    [Fact]
    public void What_a_fully_covered_bill_did_not_need_is_kept()
    {
        Assert.Equal("₱4,000.00 of it was taken off the April 2026 bill. ₱1,000.00 should be left for the next one.", _payments.OnBill(Bill(4000m, 4000m)));
        Assert.Equal((1000m, true), (_payments.Left, _payments.All[0].Received));
    }

    [Theory]
    [InlineData(2000, "₱2,000.00 of it was taken off the April 2026 bill. ₱3,000.00 is missing")]
    [InlineData(0, "The April 2026 bill does not show it. ₱5,000.00 is missing")]
    public void Says_so_when_a_bill_asks_for_money_the_payment_should_cover(int credits, string text)
    {
        Assert.StartsWith(text, _payments.OnBill(Bill(6000m, credits)));
        Assert.False(_payments.All[0].Received);
    }

    [Fact]
    public void Payments_made_after_the_bill_wait_for_the_next_one()
    {
        _payments.Add(300m, new DateOnly(2026, 4, 20));
        _payments.OnBill(Bill(6000m, 5300m));
        Assert.Equal(300m, _payments.Left);
        _payments.Remove(_payments.All[0].Id);
        Assert.Equal(0m, _payments.Left);
    }
}
