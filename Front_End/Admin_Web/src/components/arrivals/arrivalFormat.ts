/** BHA-CHECKOUT-001-PR12F: the date/time text helpers of the Arrivals screens (moved out of ArrivalsWorkspace so the request panel can share them without a circular import). */

/** `yyyy-MM-dd` → `dd/MM/yyyy` by text only (a date-only value has no time zone to convert). */
export const showDate = (date: string) => date.split("-").reverse().join("/");

/** The day before a `yyyy-MM-dd` date, by calendar arithmetic that does not depend on the browser's time zone. */
export function dayBefore(date: string): string {
  const [y, m, d] = date.split("-").map(Number);
  return new Date(Date.UTC(y, m - 1, d - 1)).toISOString().slice(0, 10);
}

/** A UTC instant as `HH:mm dd/MM/yyyy` on the clock of `timeZoneId` (the Property's); if the zone is unknown, the UTC instant says so. */
export function showInZone(instantUtc: string, timeZoneId: string): string {
  try {
    const parts = new Intl.DateTimeFormat("en-GB", { timeZone: timeZoneId, year: "numeric", month: "2-digit", day: "2-digit", hour: "2-digit", minute: "2-digit", hourCycle: "h23" }).formatToParts(new Date(instantUtc));
    const at = (type: string) => parts.find((p) => p.type === type)?.value ?? "";
    return `${at("hour")}:${at("minute")} ${at("day")}/${at("month")}/${at("year")}`;
  } catch {
    return `${instantUtc} (UTC)`;
  }
}
