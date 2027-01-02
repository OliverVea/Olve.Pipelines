import type { PipelineDisabled } from '@olve/api';
import { formatRelative } from '../components/relative-time.js';

const DAY_MS = 24 * 60 * 60 * 1000;
const MONTHS = [
  'Jan',
  'Feb',
  'Mar',
  'Apr',
  'May',
  'Jun',
  'Jul',
  'Aug',
  'Sep',
  'Oct',
  'Nov',
  'Dec',
];
const pad = (n: number) => String(n).padStart(2, '0');

/** "1 Feb" (local time). */
export function shortDay(iso: string): string {
  const d = new Date(iso);
  return `${d.getDate()} ${MONTHS[d.getMonth()]}`;
}

/** "1 Feb 2027 10:00" (local time). */
export function longTime(iso: string): string {
  const d = new Date(iso);
  return `${shortDay(iso)} ${d.getFullYear()} ${pad(d.getHours())}:${pad(d.getMinutes())}`;
}

/** "Disabled by oliver 2 days ago: <reason>. Enables 1 Feb 2027 10:00 (in 58 days)." */
export function disabledText(d: PipelineDisabled, now: Date): string {
  const reason = /[.!?]$/.test(d.reason) ? d.reason : `${d.reason}.`;
  const ago = formatRelative(new Date(d.at));
  if (!d.enableAt)
    return `Disabled by ${d.by} ${ago}: ${reason} Until someone enables it.`;
  const left = Math.max(0, Math.round((Date.parse(d.enableAt) - now.getTime()) / DAY_MS));
  const inDays = left === 0 ? 'today' : `in ${left} day${left === 1 ? '' : 's'}`;
  return `Disabled by ${d.by} ${ago}: ${reason} Enables ${longTime(d.enableAt)} (${inDays}).`;
}

/**
 * "3 triggers skipped while disabled (newest: push 4f2a9c1, 12 minutes ago). They are not replayed."; the
 * trigger's name follows its kind when they differ. Null when none.
 */
export function skippedText(d: PipelineDisabled): string | null {
  if (!d.skippedCount) return null;
  const newest = d.skipped[0];
  const n = d.skippedCount;
  let which = '';
  if (newest) {
    const name =
      newest.trigger && newest.trigger !== newest.kind ? ` '${newest.trigger}'` : '';
    const detail = newest.detail
      ? ` ${newest.kind === 'push' ? newest.detail.slice(0, 7) : newest.detail}`
      : '';
    which = ` (newest: ${newest.kind}${name}${detail}, ${formatRelative(new Date(newest.at))})`;
  }
  return `${n} trigger${n === 1 ? '' : 's'} skipped while disabled${which}. They are not replayed.`;
}

/** The row tag's hover text: who and when, the full reason, and the enable-at time. */
export function disabledTitle(d: PipelineDisabled): string {
  const until = d.enableAt ? ` Enables ${longTime(d.enableAt)}.` : '';
  return `Disabled by ${d.by} ${formatRelative(new Date(d.at))}: ${d.reason}${until}`;
}
