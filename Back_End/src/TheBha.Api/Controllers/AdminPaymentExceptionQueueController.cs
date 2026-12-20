using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using TheBha.Api.Authentication;
using TheBha.Application.Payments;

namespace TheBha.Api.Controllers;

/// <summary>One Charge that waits for a person. Internal ids and what tells the two kinds apart; no amount, reference or guest data.</summary>
public sealed record PaymentExceptionItemDto(Guid ChargeId, Guid AttemptId, string Disposition, string? ReviewReason, bool EvidenceConflictMarked);

/// <summary>The first page of the Property's queue. <c>HasMore</c> counts this Property's Charges only; there is no total.</summary>
public sealed record PaymentExceptionQueueDto(IReadOnlyList<PaymentExceptionItemDto> Items, bool HasMore);

/// <summary>
/// BHA-CHECKOUT-001-PR17: a Manager reads the Charges of ONE Property that wait for a person (under review, or Pending with a conflict on their own evidence). Needs <see cref="StaffPermission.PaymentExceptionQueueRead"/>
/// at the route's Property, read from the database on every request, AND the Property in <c>Booking:PaymentExceptionQueue:PropertyIds</c> (empty by default = off everywhere): FrontDesk, the folio read, a global right and
/// a membership of another Property are never enough. Order: no route in LocalGate mode (404); no Staff session (401); no permission here (403); Property not in the list (404); then <c>limit</c> (400); then one read. Authorization runs before the query string is looked at, so a caller without the right never learns whether a <c>limit</c> was valid.
/// Every answer has <c>Cache-Control: no-store</c>. Read only: no write, no lock, no provider call, and no right to refund, approve or record money. A Charge whose Property cannot be told is in no answer, no count.
/// </summary>
[ApiController]
[Route("api/admin/v1/properties/{propertyId:guid}/payment-exceptions")]
public sealed class AdminPaymentExceptionQueueController(IPaymentExceptionQueueReader reader, PaymentExceptionQueuePilot pilot) : ControllerBase
{
    private const int DefaultLimit = 50;

    [HttpGet]
    [StaffCalendarPermission(StaffPermission.PaymentExceptionQueueRead, typeof(WebsiteClosedInLocalGateFilter))]
    [ProducesResponseType(typeof(PaymentExceptionQueueDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(void), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PaymentExceptionQueueDto>> Get(
        Guid propertyId,
        // A string so binding can never fail (an early 400 before the gate): TryReadLimit re-reads Request.Query to see empty and repeated values.
        [FromQuery] string? limit,
        CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        if (!pilot.Allows(propertyId))
        {
            return NotFound();
        }

        if (!TryReadLimit(out var pageSize))
        {
            return Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid payment exception list",
                detail: $"limit must be a whole number from 1 to {IPaymentExceptionQueueReader.MaxPageSize}.");
        }

        var page = await reader.ReadFirstPageAsync(propertyId, pageSize, cancellationToken);
        return Ok(new PaymentExceptionQueueDto(
            [.. page.Items.Select(item => new PaymentExceptionItemDto(item.ChargeId, item.AttemptId, item.Disposition.ToString(), item.ReviewReason?.ToString(), item.EvidenceConflictMarked))],
            page.HasMore));
    }

    /// <summary>Strict: absent means the default; one value, digits only, from 1 to the port's maximum. Unknown parameters are ignored.</summary>
    private bool TryReadLimit(out int limit)
    {
        limit = DefaultLimit;
        return !Request.Query.TryGetValue("limit", out var raw) ||
            (raw.Count == 1 && int.TryParse(raw[0], NumberStyles.None, CultureInfo.InvariantCulture, out limit) && limit is >= 1 and <= IPaymentExceptionQueueReader.MaxPageSize);
    }
}
