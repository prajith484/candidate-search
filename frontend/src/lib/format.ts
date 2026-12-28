const dateFormatter = new Intl.DateTimeFormat(undefined, {
  year: 'numeric',
  month: 'short',
  day: 'numeric',
});

/** Formats an ISO timestamp as a readable local date. A missing last-login value is shown as "Never". */
export function formatDate(value: string | null | undefined): string {
  if (!value) return 'Never';
  const date = new Date(value);
  if (Number.isNaN(date.getTime())) return '—';
  return dateFormatter.format(date);
}

export function dash(value: string | null | undefined): string {
  return value && value.trim() ? value : '—';
}
