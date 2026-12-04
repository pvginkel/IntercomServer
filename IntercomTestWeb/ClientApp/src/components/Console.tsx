import { useStore } from '../store';
import { Toolbar } from './Toolbar';
import { SimDeviceCard } from './SimDeviceCard';
import { RealDeviceCard } from './RealDeviceCard';

// Natural sort on the id the card shows as its header, so intercom-2 comes before intercom-10.
const collator = new Intl.Collator(undefined, { numeric: true, sensitivity: 'base' });
const byId = (a: { id: string }, b: { id: string }) => collator.compare(a.id, b.id);

export function Console() {
  const { sim, real } = useStore();

  const simList = Object.values(sim).sort(byId);
  // Mirror the WPF app, which only shows a real device once its configuration has arrived.
  const realList = Object.values(real)
    .filter((device) => device.config)
    .sort(byId);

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
