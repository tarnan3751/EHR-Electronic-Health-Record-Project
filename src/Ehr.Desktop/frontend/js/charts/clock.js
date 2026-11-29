// Times from the offline copy. Imports nothing.

// A time from the offline copy on the clinic's clock, labeled: "2026-11-15 14:05 CST". The copy says which zone;
// one made before it did, or naming a zone this machine doesn't know, is shown in UTC, labeled, as before.
export function clinicStamp(text, zone, withTime = true) {
  const utc = withTime ? `${text.slice(0, 10)} ${text.slice(11, 16)} UTC` : text.slice(0, 10);
  if (!zone) return utc;
  try {
    const parts = Object.fromEntries(new Intl.DateTimeFormat('en-US', {
      timeZone: zone, year: 'numeric', month: '2-digit', day: '2-digit', hour: '2-digit', minute: '2-digit',
      hourCycle: 'h23', timeZoneName: 'short',
    }).formatToParts(new Date(text)).map((part) => [part.type, part.value]));
    const day = `${parts.year}-${parts.month}-${parts.day}`;
    return withTime ? `${day} ${parts.hour}:${parts.minute} ${parts.timeZoneName}` : day;
  } catch {
    return utc;
  }
}
