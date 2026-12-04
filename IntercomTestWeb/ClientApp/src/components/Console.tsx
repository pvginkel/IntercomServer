import { useStore } from '../store';
import type { DeviceConfiguration } from '../types';
import { Toolbar } from './Toolbar';
import { SimDeviceCard } from './SimDeviceCard';
import { RealDeviceCard } from './RealDeviceCard';

// Natural sort on the display name (the card's Name row, falling back to the id), so Intercom 2
// comes before Intercom 10. The id breaks ties, so devices sharing a name keep a stable order.
const collator = new Intl.Collator(undefined, { numeric: true, sensitivity: 'base' });
type Listed = { id: string; config?: DeviceConfiguration };
const displayName = (device: Listed) => device.config?.device?.name ?? device.id;
const byName = (a: Listed, b: Listed) =>
  collator.compare(displayName(a), displayName(b)) || collator.compare(a.id, b.id);

export function Console() {
  const { sim, real } = useStore();

  const simList = Object.values(sim).sort(byName);
  // Mirror the WPF app, which only shows a real device once its configuration has arrived.
  const realList = Object.values(real)
    .filter((device) => device.config)
    .sort(byName);

  return (
    <div className="console">
      <Toolbar />
      <div className="device-lists">
        {simList.length === 0 && realList.length === 0 && (
          <p className="empty">
            No devices yet. Add a simulated device, or wait for real devices to appear on the bus.
          </p>
        )}
        {simList.map((device) => (
          <SimDeviceCard key={device.id} device={device} />
        ))}
        {realList.map((device) => (
          <RealDeviceCard key={device.id} device={device} />
        ))}
      </div>
    </div>
  );
}
