namespace TheBha.Api.Controllers;

/// <summary>
/// BHA-CHECKOUT-001-PR13D0: the narrow CORS policy of <c>POST …/folio/cash-payments</c>. The Admin UI sends this route's <c>Idempotency-Key</c> request header from another origin (direct mode), which a browser
/// refuses unless the preflight lists it. The policy is the shared Staff write policy (same HTTPS Admin origins, POST only, credentials, <c>Content-Type</c>) plus exactly that one header, and is attached only to the action
/// that carries the marker below (<c>Program.cs</c>), so no other Admin route is widened. CORS authorizes nothing: the Staff write boundary, the gates and the idempotency contract still decide.
/// </summary>
public static class AdminCashPaymentCors
{
    public const string Policy = "admin-staff-cash-payment";

    public const string IdempotencyKey = "Idempotency-Key";
}

/// <summary>Marks the one Staff POST that reads <c>Idempotency-Key</c> from a browser (record cash received at the desk); its CORS policy allows that request header.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class AdminCashPaymentIdempotencyHeaderAttribute : Attribute;
