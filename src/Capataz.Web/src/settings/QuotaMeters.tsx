// One bar per quota window of a provider, read from the usage meters.
import { usage } from '../store';
import './base.css';
import './QuotaMeters.css';
import { quotaWindows, type ProviderInfo } from './providers';

export function QuotaMeters(p: { provider: ProviderInfo }) {
  const windows = quotaWindows(p.provider.usageId, usage.value ?? []);
  if (windows.length === 0) return null;
  return (
    <div class="set-quota-meters">
      {windows.map((w) => (
        <div key={w.label} class={`set-quota-row${w.percent >= 85 ? ' high' : ''}`}
          role="img" aria-label={`${w.label}: ${w.percent}% usado`}>
          <span class="set-quota-label">{w.label}</span>
          <span class="set-quota-bar"><span style={{ width: `${w.percent}%` }} /></span>
          <span class="set-quota-pct">{w.percent}%</span>
        </div>
      ))}
    </div>
  );
}
