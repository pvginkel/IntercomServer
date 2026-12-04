import { useSyncExternalStore } from 'react';
import type { CalibrationStatus, DeviceConfiguration, DeviceState, DeviceLedAction, WsMessage } from './types';

export interface RealDevice {
  id: string;
  config?: DeviceConfiguration;
  state?: DeviceState;
}

export interface SimDevice {
  id: string;
  config?: DeviceConfiguration;
  state?: DeviceState;
  ledRed?: DeviceLedAction;
  ledGreen?: DeviceLedAction;
  // Undefined where the device has no choice of endpoint (the backend runs without
  // SIM_ADVERTISE_HOST).
  podEndpoint?: boolean;
}

interface StoreState {
  connected: boolean;
  autoAccept: boolean;
  // The occasional sound's loudness in LUFS, as the server publishes it; null until it has.
  occasionalLoudness: number | null;
  real: Record<string, RealDevice>;
  sim: Record<string, SimDevice>;
  // Latest calibration status per device id.
  calibration: Record<string, CalibrationStatus>;
}

let state: StoreState = {
  connected: false,
  autoAccept: false,
  occasionalLoudness: null,
  real: {},
  sim: {},
  calibration: {},
};
const listeners = new Set<() => void>();

function set(next: StoreState) {
  state = next;
  for (const listener of listeners) listener();
}

function without<T>(map: Record<string, T>, key: string): Record<string, T> {
  const next = { ...map };
  delete next[key];
  return next;
}

function subscribe(listener: () => void) {
  listeners.add(listener);
  return () => {
    listeners.delete(listener);
  };
}

export function useStore(): StoreState {
  return useSyncExternalStore(subscribe, () => state);
}

export function setConnected(connected: boolean) {
  set({ ...state, connected });
}

export function setCalibration(id: string, status: CalibrationStatus) {
  set({ ...state, calibration: { ...state.calibration, [id]: status } });
}

export function applyMessage(message: WsMessage) {
  switch (message.type) {
    case 'server-settings':
      set({ ...state, autoAccept: message.auto_accept });
      break;

    case 'server-state':
      set({ ...state, occasionalLoudness: message.occasional_loudness ?? null });
      break;

    case 'device-config':
      if (message.kind === 'real') {
        const current = state.real[message.id] ?? { id: message.id };
        set({ ...state, real: { ...state.real, [message.id]: { ...current, config: message.config } } });
      } else {
        const current = state.sim[message.id] ?? { id: message.id };
        set({
          ...state,
          sim: {
            ...state.sim,
            [message.id]: { ...current, config: message.config, podEndpoint: message.pod_endpoint },
          },
        });
      }
      break;

    case 'device-state':
      if (message.kind === 'real') {
        const current = state.real[message.id] ?? { id: message.id };
        set({ ...state, real: { ...state.real, [message.id]: { ...current, state: message.state } } });
      } else {
        const current = state.sim[message.id] ?? { id: message.id };
        set({
          ...state,
          sim: {
            ...state.sim,
            [message.id]: {
              ...current,
              state: message.state,
              ledRed: message.led_red,
              ledGreen: message.led_green,
            },
          },
        });
      }
      break;

    case 'calibration':
      setCalibration(message.id, message.status);
      break;

    case 'device-removed':
      if (message.id in state.calibration) {
        set({ ...state, calibration: without(state.calibration, message.id) });
      }
      if (message.kind === 'real') {
        set({ ...state, real: without(state.real, message.id) });
      } else {
        set({ ...state, sim: without(state.sim, message.id) });
      }
      break;

    case 'aec-status':
      // Reserved for Phase C (the AEC view); ignored for now.
      break;
  }
}
