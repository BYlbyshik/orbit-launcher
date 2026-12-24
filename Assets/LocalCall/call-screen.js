'use strict';

const screenModes = {
  '720': { width: 1280, height: 720, fps: 30, bitrate: 3000000 },
  '1080': { width: 1920, height: 1080, fps: 60, bitrate: 7000000 }
};
const requestedCaptureModes = new WeakMap();

function screenProfile(quality, priority) {
  const mode = quality === '1080' ? screenModes['1080'] : screenModes['720'];
  const motion = priority === 'motion' || (priority !== 'detail' && mode.fps > 30);
  return {
    mode,
    hint: motion ? 'motion' : 'detail',
    degradation: motion ? 'maintain-framerate' : 'maintain-resolution'
  };
}

async function applyScreenCapture(track, profile) {
  const { mode, hint } = profile;
  if ('contentHint' in track && track.contentHint !== hint) track.contentHint = hint;
  if (requestedCaptureModes.get(track) === mode) return;
  const frameRate = { ideal: mode.fps, max: mode.fps };
  try {
    await track.applyConstraints({ width: { ideal: mode.width, max: mode.width },
      height: { ideal: mode.height, max: mode.height }, frameRate });
  } catch (error) {
    if (track.readyState === 'ended' || !['OverconstrainedError', 'NotSupportedError'].includes(error?.name)) return;
    // Leave dimensions to the sender when the capture source cannot apply the geometry.
    try { await track.applyConstraints({ frameRate }); }
    catch { return; }
  }
  requestedCaptureModes.set(track, mode);
}

async function configureScreenSender(sender, profile, recipients) {
  const track = sender?.track;
  if (!track || track.readyState !== 'live') return;
  const { mode, degradation } = profile;
  const resolution = track.getSettings();

  function parameters(preference) {
    const result = sender.getParameters();
    const encoding = result.encodings?.[0];
    if (!encoding) return null;
    // Direct group calls send a separate stream per participant.
    encoding.maxBitrate = Math.floor(mode.bitrate * 2 / Math.max(2, recipients));
    encoding.maxFramerate = mode.fps;
    encoding.scaleResolutionDownBy = Math.max(1,
      (resolution.width || 0) / mode.width, (resolution.height || 0) / mode.height);
    if (preference) result.degradationPreference = preference;
    return result;
  }

  const requested = parameters(degradation);
  if (!requested) return;
  try { await sender.setParameters(requested); }
  catch (error) {
    if (!['TypeError', 'NotSupportedError'].includes(error?.name) || sender.track !== track) throw error;
    const fallback = parameters();
    if (fallback) await sender.setParameters(fallback);
  }
}
