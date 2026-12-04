import type { AudioConfiguration, CalibrationStatus } from './types';

async function request(method: string, path: string, body?: unknown): Promise<Response> {
  const response = await fetch(`/api${path}`, {
    method,
    headers: body !== undefined ? { 'Content-Type': 'application/json' } : undefined,
    body: body !== undefined ? JSON.stringify(body) : undefined,
  });

  if (!response.ok) {
    let text = await response.text().catch(() => '');
    try {
      const json = JSON.parse(text);
      text = json?.error ?? json?.message ?? json?.detail ?? json?.title ?? text;
      if (typeof text !== 'string') text = JSON.stringify(text);
    } catch {
      // Plain text body.
    }
    throw new Error(`${response.status} ${response.statusText}${text ? `: ${text}` : ''}`);
  }
  return response;
}

async function send(method: string, path: string, body?: unknown): Promise<void> {
  await request(method, path, body);
}

const id = (value: string) => encodeURIComponent(value);

export const api = {
  setVolume: (device: string, volume: number) =>
    send('POST', `/devices/${id(device)}/volume`, { volume }),
  setEnabled: (device: string, enabled: boolean) =>
    send('POST', `/devices/${id(device)}/enabled`, { enabled }),
  playOccasionalSoundOn: (device: string) =>
    send('POST', `/devices/${id(device)}/occasional-sound`),
  identify: (device: string) => send('POST', `/devices/${id(device)}/identify`),
  restart: (device: string) => send('POST', `/devices/${id(device)}/restart`),
  setAudioConfig: (device: string, config: AudioConfiguration) =>
    send('POST', `/devices/${id(device)}/audio-config`, config),
  startCalibration: async (device: string): Promise<CalibrationStatus> =>
    (await request('POST', `/devices/${id(device)}/calibration`)).json(),
  cancelCalibration: (device: string) => send('DELETE', `/devices/${id(device)}/calibration`),
  getCalibration: async (device: string): Promise<CalibrationStatus | null> => {
    try {
      return await (await request('GET', `/devices/${id(device)}/calibration`)).json();
    } catch (error) {
      if (String(error).startsWith('Error: 404')) return null;
      throw error;
    }
  },
  removeDevice: (device: string) => send('DELETE', `/devices/${id(device)}`),

  addSimDevice: () => send('POST', '/sim-devices'),
  removeSimDevice: (device: string) => send('DELETE', `/sim-devices/${id(device)}`),
  simAction: (device: string, action: 'click' | 'long_click') =>
    send('POST', `/sim-devices/${id(device)}/action`, { action }),
  setSimPodEndpoint: (device: string, enabled: boolean) =>
    send('POST', `/sim-devices/${id(device)}/pod-endpoint`, { enabled }),

  doorbell: () => send('POST', '/server/doorbell'),
  playOccasionalSound: () => send('POST', '/server/occasional-sound'),
  setOccasionalLoudness: (loudness: number) =>
    send('POST', '/server/occasional-loudness', { loudness }),
  setAutoAccept: (enabled: boolean) => send('POST', '/server/auto-accept', { enabled }),
};
