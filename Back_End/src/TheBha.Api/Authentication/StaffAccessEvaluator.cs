using Microsoft.EntityFrameworkCore;
using TheBha.Infrastructure.Identity;
using TheBha.Infrastructure.Persistence;

namespace TheBha.Api.Authentication;

/// <summary>PMS-ADMIN-AUTH-001 §4: the fixed Admin Calendar permissions.</summary>
public enum StaffPermission
{
    BoardRead,
    AssignmentWrite,
    BlockWrite,
    AssignmentCrossRoomType,

    /// <summary>ADR 0009: manage the booking promotions of the Property (read and write). Manager only.</summary>
    PromotionManage,

    /// <summary>BHA-CHECKOUT-001-PR04: read and change who receives the booking notifications of the Property (Staff addresses and the fallback). Manager only; never a chain-wide right.</summary>
    BookingNotificationManage,

    /// <summary>BHA-CHECKOUT-001-PR10A.1 (ADR 0007 amendment): read the check-in state of a Reservation at the Property and record its check-in (PR10A.2). FrontDesk and Manager. Covers check-in only; no-show and cancellation by Staff are decided in their own work items.</summary>
    ReservationCheckIn,

    /// <summary>BHA-CHECKOUT-001-PR10B (ADR 0007 amendment): confirm that a guest did not arrive, which ends the booking's commitment and frees its rooms. Manager only, at a Property the Owner listed in <c>Booking:NoShow:PropertyIds</c>; FrontDesk keeps check-in and gets 403 here.</summary>
    ReservationNoShow,

    /// <summary>BHA-CHECKOUT-001-PR10C (ADR 0007 amendment): cancel a booking for the guest under the booking's own cutoff, with no override. Manager only, at a Property the Owner listed in <c>Booking:Cancellation:PropertyIds</c>; FrontDesk gets 403 here.</summary>
    ReservationCancel,

    /// <summary>BHA-CHECKOUT-001-PR11B (ADR 0007 amendment): read the Arrivals list of the Property (confirmed bookings due today or yesterday, not yet checked in). Read only. FrontDesk and Manager, at a Property the Owner listed in <c>Booking:Arrivals:PropertyIds</c>.</summary>
    ReservationArrivalsRead,

    /// <summary>BHA-CHECKOUT-001-PR12E (ADR 0007 amendment): approve or decline a guest's after-hours arrival request, which on approval moves the booking's no-show deadline. Manager only, at a Property the Owner listed in <c>Booking:ReservationManagement:ArrivalRequests:PropertyIds</c>; FrontDesk gets 403 here.</summary>
    ReservationArrivalRequestDecide,

    /// <summary>BHA-CHECKOUT-001-PR13A (ADR 0007 amendment): read the folio balance (receivable, collected, balance due) of one Reservation of the Property. Read only. Manager only, at a Property the Owner listed in <c>Booking:Folio:PropertyIds</c>; FrontDesk and a global right are never enough.</summary>
    ReservationFolioRead,

    /// <summary>BHA-CHECKOUT-001-PR13B (ADR 0007 amendment): record cash a Manager confirms was received at the desk, as one Payment of the Reservation's folio. Manager only, at a Property in both <c>Booking:Folio:PropertyIds</c> and <c>Booking:Folio:CashPaymentPropertyIds</c>; the read permission, FrontDesk and a global right never stand in for it.</summary>
    ReservationFolioPaymentRecord,

    /// <summary>BHA-CHECKOUT-001-PR17 (ADR 0007 amendment): read the Charges of the Property that wait for a person (under review, or Pending with a conflict on their evidence). Read only. Manager only; the folio read, a global right and a Manager membership at another Property never stand in for it. It gives no right to record money, refund or approve.</summary>
    PaymentExceptionQueueRead
}

/// <summary>
/// CUST-WEB-HEADER-001-CP02: a permission that belongs to the Staff member, not to a Property (ADR 0008). It
/// is not part of <see cref="StaffPermission"/>, so the FrontDesk/Manager Calendar matrix cannot be widened by it.
/// </summary>
public enum StaffGlobalPermission
{
    WebsiteSettingsManage,

    /// <summary>BHA-BLOG-001 (ADR 0010): write Blog drafts. Does not publish.</summary>
    BlogEdit,

    /// <summary>BHA-BLOG-001 (ADR 0010): publish, unpublish, archive and structure the Blog (categories, pins, settings).</summary>
    BlogPublish,

    /// <summary>BHA-BLOG-001 (ADR 0010): see the Blog Admin and upload a picture — satisfied by <see cref="BlogEdit"/> or <see cref="BlogPublish"/>.</summary>
    BlogAccess
}

/// <summary>
/// The fixed role → permission map (Owner decision): <c>FrontDesk</c> reads the board and writes
/// assignments and blocks; <c>Manager</c> also places assignments across RoomTypes. Any other role
/// or permission value grants nothing.
/// </summary>
public static class StaffPermissions
{
    public static bool RoleGrants(string? role, StaffPermission permission) => role switch
    {
        StaffRole.FrontDesk => permission is StaffPermission.BoardRead
            or StaffPermission.AssignmentWrite
            or StaffPermission.BlockWrite
            or StaffPermission.ReservationCheckIn
            or StaffPermission.ReservationArrivalsRead,
        StaffRole.Manager => permission is StaffPermission.BoardRead
            or StaffPermission.AssignmentWrite
            or StaffPermission.BlockWrite
            or StaffPermission.AssignmentCrossRoomType
            or StaffPermission.PromotionManage
            or StaffPermission.BookingNotificationManage
            or StaffPermission.ReservationCheckIn
            or StaffPermission.ReservationNoShow
            or StaffPermission.ReservationCancel
            or StaffPermission.ReservationArrivalsRead
            or StaffPermission.ReservationArrivalRequestDecide
            or StaffPermission.ReservationFolioRead
            or StaffPermission.ReservationFolioPaymentRecord
            or StaffPermission.PaymentExceptionQueueRead,
        _ => false
    };

    /// <summary>The names <c>me</c> and login report: the global permissions the database grants this account right now.</summary>
    public static IReadOnlyList<string> GlobalNames(bool canManageWebsite, bool canEditBlog = false, bool canPublishBlog = false)
    {
        var names = new List<string>();
        if (canManageWebsite)
        {
            names.Add(nameof(StaffGlobalPermission.WebsiteSettingsManage));
        }

        if (canEditBlog)
        {
            names.Add(nameof(StaffGlobalPermission.BlogEdit));
        }

        if (canPublishBlog)
        {
            names.Add(nameof(StaffGlobalPermission.BlogPublish));
        }

        return names;
    }
}

/// <summary>
/// PMS-ADMIN-AUTH-001-CP04: the one authorization seam. The resource is the route's Property;
/// roles, Property ids and permissions are never taken from the cookie, body or query.
/// </summary>
public interface IStaffAccessEvaluator
{
    Task<bool> HasPermissionAsync(
        Guid staffId,
        Guid propertyId,
        StaffPermission permission,
        CancellationToken cancellationToken);

    /// <summary>
    /// PMS-ADMIN-AUTH-001-CP05: the role this active Staff member holds at this Property right
    /// now, or <c>null</c>. A caller that authorizes with it keeps it for the rest of the request,
    /// so the permission check and anything recorded about it (audit evidence) use one role.
    /// </summary>
    Task<string?> GetRoleAsync(Guid staffId, Guid propertyId, CancellationToken cancellationToken);

    /// <summary>
    /// CUST-WEB-HEADER-001-CP02: whether this Staff member holds the global permission right now: the account
    /// exists, is active, and the flag is set in the database. Read on every call, never cached or taken from the cookie.
    /// </summary>
    Task<bool> HasGlobalPermissionAsync(Guid staffId, StaffGlobalPermission permission, CancellationToken cancellationToken);
}

/// <summary>
/// Reads the current membership of this Staff member at this Property from the database on every
/// call — no cache — and grants only what <see cref="StaffPermissions"/> maps that role to. No
/// membership, a disabled Staff member or another Property's membership grants nothing.
/// </summary>
public sealed class StaffAccessEvaluator(TheBhaDbContext database) : IStaffAccessEvaluator
{
    public async Task<bool> HasPermissionAsync(
        Guid staffId,
        Guid propertyId,
        StaffPermission permission,
        CancellationToken cancellationToken) =>
        StaffPermissions.RoleGrants(await GetRoleAsync(staffId, propertyId, cancellationToken), permission);

    public Task<bool> HasGlobalPermissionAsync(Guid staffId, StaffGlobalPermission permission, CancellationToken cancellationToken) =>
        permission switch
        {
            StaffGlobalPermission.WebsiteSettingsManage => database.StaffAccounts.AsNoTracking()
                .AnyAsync(account => account.Id == staffId && account.IsActive && account.CanManageWebsite, cancellationToken),
            StaffGlobalPermission.BlogEdit => database.StaffAccounts.AsNoTracking()
                .AnyAsync(account => account.Id == staffId && account.IsActive && account.CanEditBlog, cancellationToken),
            StaffGlobalPermission.BlogPublish => database.StaffAccounts.AsNoTracking()
                .AnyAsync(account => account.Id == staffId && account.IsActive && account.CanPublishBlog, cancellationToken),
            StaffGlobalPermission.BlogAccess => database.StaffAccounts.AsNoTracking()
                .AnyAsync(account => account.Id == staffId && account.IsActive && (account.CanEditBlog || account.CanPublishBlog), cancellationToken),
            _ => Task.FromResult(false)
        };

    public Task<string?> GetRoleAsync(Guid staffId, Guid propertyId, CancellationToken cancellationToken) =>
        (from membership in database.StaffPropertyMemberships.AsNoTracking()
         join staff in database.StaffAccounts.AsNoTracking()
             on membership.StaffAccountId equals staff.Id
         where membership.StaffAccountId == staffId &&
               membership.PropertyId == propertyId &&
               staff.IsActive
         select membership.Role)
        .SingleOrDefaultAsync(cancellationToken);
}
