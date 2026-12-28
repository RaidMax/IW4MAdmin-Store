using System.Globalization;
using IW4MAdmin.Store.Services;

namespace IW4MAdmin.Store.Data;

public enum BillingPeriod { Once, Month, Year }

/// <param name="Amount">In pence or cents.</param>
public record Price(int Amount, string Currency, BillingPeriod Billing)
{
    /// <summary>All of them have two decimals, which the arithmetic here relies on.</summary>
    public static readonly string[] Currencies = ["GBP", "EUR", "USD"];

    private const decimal Min = 1, Max = 500; // Stripe takes a fixed fee per payment, so less than 1 makes no sense

    public string Number => (Amount / 100m).ToString("0.00", CultureInfo.InvariantCulture);

    public bool IsRecurring => Billing != BillingPeriod.Once;

    public override string ToString()
    {
        var symbol = Currency switch { "GBP" => "£", "EUR" => "€", "USD" => "$", _ => Currency + " " };
        return symbol + Number + Billing switch { BillingPeriod.Month => " a month", BillingPeriod.Year => " a year", _ => "" };
    }

    /// <summary>What an author entered, or null when the plugin is free.</summary>
    public static Price? Parse(ListingDetails details)
    {
        if (string.IsNullOrWhiteSpace(details.Price))
        {
            return null;
        }

        if (!decimal.TryParse(details.Price.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount) ||
            amount is < Min or > Max || amount * 100 % 1 != 0)
        {
            throw new StoreException($"Enter a price from {Min} to {Max}, such as 4.99, or leave it empty to make the plugin free.");
        }

        var currency = details.Currency.Trim().ToUpperInvariant();
        if (!Currencies.Contains(currency) || !Enum.IsDefined(details.Billing))
        {
            throw new StoreException($"Choose one of these currencies: {string.Join(", ", Currencies)}.");
        }

        return new Price((int)(amount * 100), currency, details.Billing);
    }
}
