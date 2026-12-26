/**
 * Computes per-month completed payment totals for m1..m{months},
 * starting from the customer's earliest completed payment month.
 */
export function getMonthlyPaymentBreakdown(txList, months, fallbackStartDate) {
  const completed = (txList || []).filter(
    (t) => t.status === 'Completed' && (t.amountPaid || 0) > 0 && t.transactionDate
  );

  let startDate = fallbackStartDate ? new Date(fallbackStartDate) : new Date();
  if (completed.length > 0) {
    startDate = new Date(Math.min(...completed.map((t) => new Date(t.transactionDate).getTime())));
  }

  const startYear = startDate.getFullYear();
  const startMonth = startDate.getMonth();

  const totalsByKey = {};
  for (const t of completed) {
    const d = new Date(t.transactionDate);
    const key = `${d.getFullYear()}-${d.getMonth()}`;
    totalsByKey[key] = (totalsByKey[key] || 0) + (t.amountPaid || 0);
  }

  const result = [];
  for (let i = 0; i < months; i++) {
    const d = new Date(startYear, startMonth + i, 1);
    const key = `${d.getFullYear()}-${d.getMonth()}`;
    const label = d.toLocaleString('en-US', { month: 'short', year: 'numeric' });
    result.push({ index: i + 1, label, paid: totalsByKey[key] || 0 });
  }
  return result;
}

/**
 * Formats Naira amounts compactly for monthly badges (e.g. 0, 500, 313k, 1.2m).
 */
export function formatShortNaira(amount) {
  if (!amount || amount <= 0) return '0';
  if (amount >= 1000000) {
    const m = amount / 1000000;
    return `${Number.isInteger(m) ? m : parseFloat(m.toFixed(1))}m`;
  }
  if (amount >= 1000) {
    const k = amount / 1000;
    return `${Number.isInteger(k) ? k : parseFloat(k.toFixed(1))}k`;
  }
  return `${Math.round(amount)}`;
}
