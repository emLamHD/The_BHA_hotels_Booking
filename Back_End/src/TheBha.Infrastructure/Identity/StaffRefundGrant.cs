namespace TheBha.Infrastructure.Identity;

/// <summary>
/// The right of one staff member to take one refund action at one Property (ADR 0012 A2.2 point 7). No role or membership implies it and there is no global one. A row is never deleted; its only change is the revocation.
/// Nothing issues one yet: the only rows are test fixtures.
/// </summary>
public sealed class StaffRefundGrant
{
    public Guid Id { get; set; }
    public Guid StaffAccountId { get; set; }
    public Guid PropertyId { get; set; }
    public string Action { get; set; } = string.Empty;
    public DateTimeOffset GrantedAtUtc { get; set; }
    public DateTimeOffset? RevokedAtUtc { get; set; }
}
