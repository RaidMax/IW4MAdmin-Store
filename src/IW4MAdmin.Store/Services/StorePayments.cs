using Microsoft.AspNetCore.Mvc;
using Stripe;

namespace IW4MAdmin.Store.Services;

/// <summary>The addresses Stripe sends people and events to.</summary>
public static class StorePayments
{
    public const string CompletePath = "/purchases/complete";

    public static void MapStorePayments(this WebApplication app)
    {
        // The webhook usually gets there first. This is for when it doesn't, so nobody who paid is told to wait for no reason.
        app.MapGet(CompletePath, async ([FromQuery(Name = "session_id")] string? sessionId, PaymentService payments,
            ILogger<PaymentService> logger) =>
        {
            var isActive = false;
            try
            {
                isActive = sessionId is not null && payments.IsEnabled && await payments.SyncCheckoutAsync(sessionId);
            }
            catch (Exception ex) when (ex is StripeException or HttpRequestException)
            {
                logger.LogWarning(ex, "Could not check checkout {Session}", sessionId);
            }

            return Results.Redirect($"/account?payment={(isActive ? "received" : "processing")}");
        }).RequireAuthorization();

        app.MapPost("/stripe/webhook", async (HttpContext http, PaymentService payments, ILogger<PaymentService> logger) =>
        {
            using var reader = new StreamReader(http.Request.Body);
            var body = await reader.ReadToEndAsync(http.RequestAborted);
            if (payments.ReadEvent(body, http.Request.Headers["Stripe-Signature"]) is not { } message)
            {
                return Results.Text("The signature isn't valid.", statusCode: StatusCodes.Status400BadRequest);
            }

            try
            {
                await payments.HandleEventAsync(message);
                return Results.Text("ok");
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Could not handle Stripe event {EventId}", message.Id);
                return Results.Text("Send it again later.", statusCode: StatusCodes.Status500InternalServerError);
            }
        }).WithMetadata(new RequestSizeLimitAttribute(1024 * 1024));
    }
}
