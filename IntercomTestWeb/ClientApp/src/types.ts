// Device DTOs mirror the C# wire contract (snake_case, the same shape that travels over MQTT).

export interface DeviceAudioFormat {
  channel_layout?: string;
  sample_rate?: number;
  bit_rate?: number;
}

export interface DeviceAudioFormats {
  in?: DeviceAudioFormat;
  out?: DeviceAudioFormat;
}

export interface DeviceDeviceConfiguration {
  manufacturer?: string;
  model?: string;
  name?: string;
  firmware_version?: string;
}

export interface DeviceConfiguration {
  unique_id?: string;
  audio_formats?: DeviceAudioFormats;
  device?: DeviceDeviceConfiguration;
  endpoint?: string;
}

export interface AudioConfiguration {
  volume_scale_low: number;
  volume_scale_high: number;
  enable_audio_processing: boolean;
  audio_buffer_ms: number;
  microphone_gain_bits: number;
  recording_auto_volume_enabled: boolean;
  recording_smoothing_factor: number;
  playback_auto_volume_enabled: boolean;
  playback_target_db: number;
  playback_notch_hz: number;
  playback_notch_db: number;
  playback_notch_q: number;
}

export interface DeviceState {
  online?: boolean;
  enabled?: boolean;
  red_led?: boolean;
  green_led?: boolean;
  playing?: boolean;
  recording?: boolean;
  volume?: number;
  audio_config?: AudioConfiguration | null;
}

export type CalibrationState = 'running' | 'done' | 'failed' | 'cancelled';

export interface CalibrationResult {
  // Null when the analysis failed (error says why), or found no peak (the notch off).
  frequency_hz: number | null;
  error: string | null;
  // The check that failed (ResonanceFailure); null on success.
  failure: 'too_short' | 'no_stream' | 'clipped' | 'low_snr' | 'spread' | null;
  run_frequencies_hz: number[];
  spread_hz: number;
  prominence_db: number;
  snr_db: number;
  delay_ms: number;
  search_low_hz: number;
  search_high_hz: number;
  frequencies_hz: number[];
  response_db: number[];
  run_responses_db: number[][];
  // The proposed notch, rounded. notch_db 0 means off (no resonance); all null when the run failed.
  notch_hz: number | null;
  notch_db: number | null;
  notch_q: number | null;
  // The mean response with the proposed notch applied; empty when nothing was measured.
  corrected_response_db: number[];
  warnings?: string[];
}

export interface CalibrationStatus {
  state: CalibrationState;
  step: string;
  error: string | null;
  restored: boolean;
  result: CalibrationResult | null;
}

export type LedState = 'on' | 'off' | 'blink';

export interface DeviceLedAction {
  state: LedState;
  duration?: number;
  on?: number;
  off?: number;
}

export type DeviceKind = 'real' | 'sim';

// Server -> browser push messages on /ws/events.
export type WsMessage =
  | {
      type: 'device-config';
      kind: DeviceKind;
      id: string;
      config: DeviceConfiguration;
      // Simulated devices that can choose their endpoint only: whether it is the pod endpoint.
      pod_endpoint?: boolean;
    }
  | {
      type: 'device-state';
      kind: DeviceKind;
      id: string;
      state: DeviceState;
      led_red?: DeviceLedAction;
      led_green?: DeviceLedAction;
    }
  | { type: 'device-removed'; kind: DeviceKind; id: string }
  | { type: 'calibration'; id: string; status: CalibrationStatus }
  | { type: 'server-settings'; auto_accept: boolean }
  // The server's own settings, as it publishes them; the loudness is absent until it has.
  | { type: 'server-state'; occasional_loudness?: number }
  | { type: 'aec-status'; state: string; has_sample: boolean };
