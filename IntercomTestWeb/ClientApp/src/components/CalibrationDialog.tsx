import { useEffect, useRef, useState } from 'react';
import { api } from '../api';
import { setCalibration, useStore } from '../store';
import type { AudioConfiguration, CalibrationResult } from '../types';

const W = 600;
const H = 300;
const M = { left: 44, right: 14, top: 18, bottom: 26 };
const TICKS = [100, 200, 300, 500, 1000, 2000];

const hz = (value: number) => `${Math.round(value)} Hz`;

function hasCurve(result: CalibrationResult | null | undefined): result is CalibrationResult {
  return (
    !!result &&
    Array.isArray(result.frequencies_hz) &&
    result.frequencies_hz.length > 1 &&
    Array.isArray(result.response_db) &&
    result.response_db.length === result.frequencies_hz.length
  );
}

export function ResponsePlot({
  result,
  currentHz,
}: {
  result: CalibrationResult;
  // Undefined when the device's current notch is off.
  currentHz?: number;
}) {
  const freqs = result.frequencies_hz;
  const corrected = result.corrected_response_db?.length === freqs.length ? result.corrected_response_db : [];
  const runs = (result.run_responses_db ?? []).filter((run) => run.length === freqs.length);
  const fMin = freqs[0];
  const fMax = freqs[freqs.length - 1];
  const lMin = Math.log(fMin);
  const lMax = Math.log(fMax);

  let lo = Infinity;
  let hi = -Infinity;
  for (const curve of [result.response_db, corrected, ...runs]) {
    for (const v of curve) {
      if (Number.isFinite(v)) {
        lo = Math.min(lo, v);
        hi = Math.max(hi, v);
      }
    }
  }
  if (!Number.isFinite(lo) || !Number.isFinite(hi)) {
    lo = -10;
    hi = 10;
  }
  const step = hi - lo > 40 ? 10 : 5;
  lo = Math.floor((lo - 1) / step) * step;
  hi = Math.ceil((hi + 1) / step) * step;

  const x = (f: number) => M.left + ((Math.log(f) - lMin) / (lMax - lMin)) * (W - M.left - M.right);
  const y = (db: number) => M.top + ((hi - db) / (hi - lo)) * (H - M.top - M.bottom);
  const path = (curve: number[]) =>
    curve
      .map((v, i) => (Number.isFinite(v) ? `${i === 0 ? 'M' : 'L'}${x(freqs[i]).toFixed(1)},${y(v).toFixed(1)}` : ''))
      .join(' ');

  const yTicks: number[] = [];
  for (let v = lo; v <= hi; v += step) yTicks.push(v);
  const inRange = (f: number) => f >= fMin && f <= fMax;

  const bandLow = Math.max(result.search_low_hz, fMin);
  const bandHigh = Math.min(result.search_high_hz, fMax);
  const detected = result.frequency_hz;

  return (
    <svg className="cal-plot" viewBox={`0 0 ${W} ${H}`} role="img" aria-label="Response curve">
      {bandHigh > bandLow && (
        <rect
          className="band"
          x={x(bandLow)}
          y={M.top}
          width={x(bandHigh) - x(bandLow)}
          height={H - M.top - M.bottom}
        />
      )}
      {yTicks.map((v) => (
        <g key={`y${v}`}>
          <line className="grid" x1={M.left} x2={W - M.right} y1={y(v)} y2={y(v)} />
          <text x={M.left - 5} y={y(v) + 4} textAnchor="end">
            {v}
          </text>
        </g>
      ))}
      {TICKS.filter(inRange).map((f) => (
        <g key={`x${f}`}>
          <line className="grid" x1={x(f)} x2={x(f)} y1={M.top} y2={H - M.bottom} />
          <text x={x(f)} y={H - M.bottom + 15} textAnchor="middle">
            {f >= 1000 ? `${f / 1000}k` : f}
          </text>
        </g>
      ))}
      <text x={6} y={M.top - 6}>
        dB
      </text>
      {runs.map((run, i) => (
        <path key={i} className="run" d={path(run)} />
      ))}
      <path className="mean" d={path(result.response_db)} />
      {corrected.length > 0 && <path className="corrected" d={path(corrected)} />}
      <g>
        <line className="mean" x1={W - 190} x2={W - 170} y1={M.top + 8} y2={M.top + 8} />
        <text x={W - 165} y={M.top + 12}>
          measured mean
        </text>
        {corrected.length > 0 && (
          <>
            <line className="corrected" x1={W - 190} x2={W - 170} y1={M.top + 22} y2={M.top + 22} />
            <text x={W - 165} y={M.top + 26}>
              with the notch applied
            </text>
          </>
        )}
      </g>
      {currentHz !== undefined && inRange(currentHz) && (
        <line className="current" x1={x(currentHz)} x2={x(currentHz)} y1={M.top} y2={H - M.bottom}>
          <title>{`Current notch: ${hz(currentHz)}`}</title>
        </line>
      )}
      {detected != null && inRange(detected) && (
        <g>
          <line className="detected" x1={x(detected)} x2={x(detected)} y1={M.top} y2={H - M.bottom} />
          <text
            className="detected-label"
            x={x(detected) + (x(detected) > W - 80 ? -4 : 4)}
            y={H - M.bottom - 6}
            textAnchor={x(detected) > W - 80 ? 'end' : 'start'}
          >
            {hz(detected)}
          </text>
        </g>
      )}
    </svg>
  );
}

export function CalibrationDialog({
  deviceId,
  onClose,
  onApplied,
}: {
  deviceId: string;
  onClose: () => void;
  onApplied?: (notch: Pick<AudioConfiguration, 'playback_notch_hz' | 'playback_notch_db' | 'playback_notch_q'>) => void;
}) {
  const store = useStore();
  const status = store.calibration[deviceId];
  const device = store.real[deviceId];
  const [started, setStarted] = useState(false);
  const [startError, setStartError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const startedRef = useRef(false);

  useEffect(() => {
    if (startedRef.current) return;
    startedRef.current = true;
    api
      .startCalibration(deviceId)
      .then((initial) => {
        setCalibration(deviceId, initial);
        setStarted(true);
      })
      .catch((error) => setStartError(String(error).replace(/^Error: /, '')));
  }, [deviceId]);

  // Until the start request answers, whatever the store holds is a previous run.
  const current = started ? status : undefined;
  const state = current?.state;
  const running = state === 'running';
  const done = state === 'done';
  const result = current?.result;
  const curve = hasCurve(result) ? result : null;

  const cancelAndClose = () => {
    if (started && running) api.cancelCalibration(deviceId).catch(() => {});
    onClose();
  };

  const latestConfig = device?.state?.audio_config;
  const notchDb = result?.notch_db ?? null;
  const proposalOff = notchDb === 0;
  const proposal = notchDb === null || !latestConfig
    ? null
    : proposalOff
      ? { playback_notch_hz: latestConfig.playback_notch_hz, playback_notch_db: 0, playback_notch_q: latestConfig.playback_notch_q }
      : result?.notch_hz != null && result.notch_q != null
        ? { playback_notch_hz: result.notch_hz, playback_notch_db: notchDb, playback_notch_q: result.notch_q }
        : null;
  const roundedHz = result?.frequency_hz != null ? Math.round(result.frequency_hz) : null;

  const onOk = () => {
    if (!proposal || !latestConfig) return;
    setBusy(true);
    api
      .setAudioConfig(deviceId, { ...latestConfig, ...proposal })
      .then(() => {
        onApplied?.(proposal);
        onClose();
      })
      .catch((error) => {
        alert(String(error));
        setBusy(false);
      });
  };

  const errorText = startError ?? current?.error ?? result?.error ?? null;
  const hasProposal = notchDb !== null;
  const waiting = running && hasProposal;

  return (
    <div className="modal-backdrop" onClick={cancelAndClose}>
      <div className="modal wide" onClick={(e) => e.stopPropagation()}>
        <h2>Calibrate playback notch</h2>

        {startError === null && !current && <p className="cal-step">Starting…</p>}

        {running && (
          <>
            <p className="cal-step">
              {current?.step}
              {device?.state?.online === false && ' (the intercom is offline for a moment)'}
            </p>
            <p className="cal-note">
              The intercom plays sweeps out loud and restarts twice. This takes about a minute.
            </p>
          </>
        )}
        {!running && current && current.step && <p className="cal-step">{current.step}</p>}
        {errorText && (state !== 'done' || startError) && <p className="cal-error">{errorText}</p>}

        {curve && (
          <>
            {hasProposal && (
              <p className="cal-proposal">
                {proposalOff
                  ? 'Proposed notch: off — no resonance found'
                  : `Proposed notch: ${result?.notch_hz} Hz, ${result?.notch_db?.toFixed(1)} dB, Q ${result?.notch_q?.toFixed(1)}`}
              </p>
            )}
            <ResponsePlot
              result={curve}
              currentHz={
                latestConfig && latestConfig.playback_notch_db !== 0
                  ? latestConfig.playback_notch_hz
                  : undefined
              }
            />
            <dl className="cal-results">
              <dt>Detected</dt>
              <dd>{roundedHz !== null ? hz(roundedHz) : 'none'}</dd>
              <dt>Runs</dt>
              <dd>{curve.run_frequencies_hz.map((f) => hz(f)).join(', ')}</dd>
              <dt>Spread</dt>
              <dd>{curve.spread_hz.toFixed(1)} Hz</dd>
              <dt>Prominence</dt>
              <dd>{curve.prominence_db.toFixed(1)} dB</dd>
              <dt>SNR</dt>
              <dd>{curve.snr_db.toFixed(1)} dB</dd>
            </dl>
            {curve.warnings?.map((w, i) => (
              <p className="cal-warning" key={i}>
                {w}
              </p>
            ))}
          </>
        )}

        <div className="modal-actions">
          {waiting && <span className="cal-note">Waiting for the intercom to come back…</span>}
          <span className="spacer" />
          {(done && hasProposal) || waiting ? (
            <>
              <button
                className="primary"
                onClick={onOk}
                disabled={waiting || busy || !proposal}
              >
                OK
              </button>
              <button onClick={cancelAndClose}>Cancel</button>
            </>
          ) : running ? (
            <button onClick={cancelAndClose}>Cancel</button>
          ) : (
            <button onClick={onClose}>Close</button>
          )}
        </div>
      </div>
    </div>
  );
}
