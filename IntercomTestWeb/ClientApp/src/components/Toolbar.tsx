import { useState } from 'react';
import { api } from '../api';
import { useStore } from '../store';

export function Toolbar() {
  const { connected, autoAccept, occasionalLoudness } = useStore();
  const [busy, setBusy] = useState(false);
  const [drag, setDrag] = useState<number | null>(null);
  const loudness = drag ?? occasionalLoudness;

  const run = (action: () => Promise<unknown>) => {
    setBusy(true);
    action()
      .catch((error) => alert(String(error)))
      .finally(() => setBusy(false));
  };

  // Like a device's volume: only send the value on release, not during the drag. The slider then
  // shows the server's value, once it has published it.
  const commitLoudness = () => {
    if (drag === null) return;
    setDrag(null);
    api.setOccasionalLoudness(drag).catch((error) => alert(String(error)));
  };

  return (
    <div className="toolbar">
      <button disabled={busy} onClick={() => run(() => api.addSimDevice())}>
        Add Device
      </button>
      <button disabled={busy} onClick={() => run(() => api.doorbell())}>
        Doorbell
      </button>
      <button disabled={busy} onClick={() => run(() => api.playOccasionalSound())}>
        Play Occasional Sound
      </button>
      <label
        className="slider"
        title="The loudness, in LUFS, the server levels every occasional sound to, from the next one"
      >
        Occasional Loudness
        <input
          type="range"
          min={-40}
          max={-10}
          step={1}
          value={loudness ?? -20}
          disabled={occasionalLoudness === null}
          onChange={(e) => setDrag(parseFloat(e.target.value))}
          onMouseUp={commitLoudness}
          onTouchEnd={commitLoudness}
          onKeyUp={commitLoudness}
        />
        <span className="value">{loudness === null ? '–' : `${loudness} LUFS`}</span>
      </label>
      <label className="checkbox">
        <input
          type="checkbox"
          checked={autoAccept}
          disabled={busy}
          onChange={(e) => run(() => api.setAutoAccept(e.target.checked))}
        />
        Auto Accept
      </label>
      <button disabled title="Available in Phase C">
        AEC Test
      </button>
      <span className="spacer" />
      <span className={`status ${connected ? 'ok' : 'bad'}`}>
        {connected ? 'connected' : 'disconnected'}
      </span>
    </div>
  );
}
