'use strict';

const callStatNumber = value => Number.isFinite(value) && value >= 0 ? value : null;

function streamStats(report, connection, sender, outbound) {
  const transceiver = connection.getTransceivers().find(item => item.sender === sender);
  if (!transceiver) return null;
  const track = outbound ? sender.track : transceiver.receiver.track;
  if (!track) return null;
  const type = outbound ? 'outbound-rtp' : 'inbound-rtp';
  let match = null;
  for (const stat of report.values()) {
    if (stat.type !== type || (stat.kind ?? stat.mediaType) !== 'video' ||
        !callStatNumber(stat.frameWidth) || !callStatNumber(stat.frameHeight)) continue;
    const trackId = outbound ? report.get(stat.mediaSourceId)?.trackIdentifier : stat.trackIdentifier;
    if (stat.mid == null ? trackId !== track.id : stat.mid !== transceiver.mid) continue;
    const frames = outbound ? stat.framesEncoded : stat.framesDecoded;
    if (!match || (frames ?? 0) > (outbound ? match.framesEncoded ?? 0 : match.framesDecoded ?? 0)) match = stat;
  }
  return match;
}

function callStatDelta(value, previous) {
  const a = callStatNumber(value);
  const b = callStatNumber(previous);
  return a !== null && b !== null && a >= b ? a - b : null;
}

function screenStats(stat, earlier, outbound) {
  if (!stat) return null;
  if (earlier && (earlier.frameWidth !== stat.frameWidth || earlier.frameHeight !== stat.frameHeight))
    return { width: stat.frameWidth, height: stat.frameHeight, fps: null, kbps: null };
  const time = callStatDelta(stat.timestamp, earlier?.timestamp);
  const count = outbound ? 'framesEncoded' : 'framesDecoded';
  const size = outbound ? 'bytesSent' : 'bytesReceived';
  const frames = callStatDelta(stat[count], earlier?.[count]);
  const bytes = callStatDelta(stat[size], earlier?.[size]);
  return {
    width: stat.frameWidth,
    height: stat.frameHeight,
    fps: time && frames !== null ? Math.round(frames * 1000 / time) : callStatNumber(stat.framesPerSecond),
    kbps: time && bytes !== null ? Math.round(bytes * 8 / time) : null
  };
}

function selectedMediaRoute(report) {
  const transport = [...report.values()].find(stat => stat.type === 'transport' && stat.selectedCandidatePairId);
  const pair = report.get(transport?.selectedCandidatePairId);
  if (pair?.type !== 'candidate-pair') return null;
  const local = report.get(pair.localCandidateId);
  const remote = report.get(pair.remoteCandidateId);
  const address = value => typeof value === 'string' && value.length <= 64 && /^[0-9a-f:.%]+$/i.test(value) ? value : null;
  const types = [local?.candidateType, remote?.candidateType];
  const type = types.includes('relay') ? 'relay'
    : types.every(item => ['host', 'prflx', 'srflx'].includes(item)) ? 'direct' : '';
  const protocol = local?.protocol ?? remote?.protocol;
  const rtt = callStatNumber(pair.currentRoundTripTime);
  return {
    id: pair.id, type, local: address(local?.address), remote: address(remote?.address),
    protocol: protocol === 'udp' || protocol === 'tcp' ? protocol.toUpperCase() : '',
    rtt: rtt === null ? null : Math.round(rtt * 1000)
  };
}

function peerCallQuality(report, peer, previous) {
  const route = selectedMediaRoute(report);
  const before = previous?.route?.id === route?.id ? previous?.baseline : undefined;
  const baseline = new Map();
  let received = 0;
  let lost = 0;
  const sample = stat => ({
    timestamp: stat.timestamp, framesEncoded: stat.framesEncoded, framesDecoded: stat.framesDecoded,
    frameWidth: stat.frameWidth, frameHeight: stat.frameHeight,
    bytesSent: stat.bytesSent, bytesReceived: stat.bytesReceived,
    packetsReceived: stat.packetsReceived, packetsLost: stat.packetsLost
  });
  for (const stat of report.values()) {
    if (stat.type === 'inbound-rtp' || stat.type === 'outbound-rtp') baseline.set(stat.id, sample(stat));
    if (stat.type !== 'inbound-rtp') continue;
    const prior = before?.get(stat.id);
    const deltaReceived = callStatDelta(stat.packetsReceived, prior?.packetsReceived);
    const deltaLost = callStatDelta(stat.packetsLost, prior?.packetsLost);
    if (deltaReceived === null || deltaLost === null) continue;
    received += deltaReceived;
    lost += deltaLost;
  }
  const metrics = (sender, received, outbound) => {
    const stat = outbound || received ? streamStats(report, peer.connection, sender, outbound) : null;
    return screenStats(stat, before?.get(stat?.id), outbound);
  };
  const screen = streamStats(report, peer.connection, peer.screenSender, true);
  const media = report.get(screen?.mediaSourceId);
  const screenSource = media?.type === 'media-source' && callStatNumber(media.width) && callStatNumber(media.height)
    ? { width: media.width, height: media.height, fps: callStatNumber(media.framesPerSecond) } : null;
  return {
    route,
    loss: received + lost > 0 ? lost * 100 / (received + lost) : null,
    outgoingScreen: screenStats(screen, before?.get(screen?.id), true),
    incomingScreen: metrics(peer.screenSender, peer.remote.screen, false),
    outgoingCamera: metrics(peer.cameraSender, false, true),
    incomingCamera: metrics(peer.cameraSender, peer.remote.camera, false),
    screenLimit: screen?.qualityLimitationReason,
    screenSource,
    baseline
  };
}

const lossFormat = new Intl.NumberFormat('ru-RU', { maximumFractionDigits: 1 });

function screenQualityCaption(label, stats) {
  if (!stats?.width || !stats.height) return '';
  const fps = callStatNumber(stats.fps);
  const kbps = callStatNumber(stats.kbps);
  return label + ' ' + stats.width + ' × ' + stats.height +
    (fps === null ? '' : ' · ' + Math.round(fps) + ' кадр/с') +
    (kbps === null ? '' : ' · ' + kbps + ' кбит/с');
}

function screenCaptureCaption(track, observed) {
  if (!track) return '';
  const settings = track.getSettings();
  const fps = callStatNumber(observed?.fps);
  const caption = screenQualityCaption('Захват экрана', {
    width: observed?.width ?? settings.width, height: observed?.height ?? settings.height, fps
  });
  const limit = callStatNumber(settings.frameRate);
  return caption && fps === null && limit !== null ? caption + ' · до ' + Math.round(limit) + ' кадр/с' : caption;
}

function qualityReportText(capture, rows) {
  const measured = rows.filter(row => row.measurements);
  const blocks = measured.map((row, index) =>
    ['Участник ' + (index + 1), row.measurements, row.routeLabel].filter(Boolean).join('\n'));
  return [capture, ...blocks].filter(Boolean).join('\n\n');
}

function bindCallQuality(button, panel, list, capture, empty, copy, copyStatus, members, source, requestRoute, requestCopy,
  visible = () => !document.hidden) {
  const previous = new Map();
  const elements = new Map();
  let generation = 0;
  let request = 0;
  let timer;

  function reset() {
    clearTimeout(timer);
    generation++;
    previous.clear();
    elements.clear();
    list.replaceChildren();
    capture.hidden = true;
    empty.hidden = false;
    copy.disabled = true;
    copyStatus.textContent = '';
    if (!panel.hidden && visible()) void refresh(generation);
  }

  async function refresh(current) {
    const peers = Array.from(members());
    const results = await Promise.all(peers.map(async peer => {
      if (!peer.connected || peer.recovering) return null;
      try {
        const report = await peer.connection.getStats();
        return peerCallQuality(report, peer, previous.get(peer));
      } catch { return null; }
    }));
    if (current !== generation || panel.hidden || !visible()) return;
    const observed = results.find(data => data?.screenSource)?.screenSource;
    const { track, mode } = source();
    const caption = track ? [
      'Режим показа ' + mode.width + ' × ' + mode.height + ' · до ' + mode.fps + ' кадр/с',
      screenCaptureCaption(track, observed)
    ].filter(Boolean).join('\n') : '';
    capture.textContent = caption;
    capture.hidden = !caption;
    empty.hidden = peers.length > 0;

    for (const peer of elements.keys()) {
      if (peers.includes(peer)) continue;
      elements.get(peer).row.remove();
      elements.delete(peer);
      previous.delete(peer);
    }

    peers.forEach((peer, index) => {
      const data = results[index];
      if (data) previous.set(peer, data);
      else previous.delete(peer);
      let entry = elements.get(peer);
      if (!entry) {
        const row = document.createElement('li');
        row.className = 'quality-row';
        const name = document.createElement('strong');
        name.textContent = peer.name;
        const values = document.createElement('div');
        const adapter = document.createElement('div');
        adapter.className = 'quality-adapter';
        adapter.hidden = true;
        row.append(name, values, adapter);
        list.append(row);
        entry = { row, values, adapter, measurements: '', routeLabel: '', routeKey: '', routeRequest: 0, refreshRoute: 0 };
        elements.set(peer, entry);
      }
      const route = data?.route;
      const key = route?.type !== 'relay' && (route?.local || route?.remote)
        ? JSON.stringify([route.id, route.local, route.remote]) : '';
      if (key !== entry.routeKey) {
        entry.routeKey = key;
        entry.routeRequest = 0;
        entry.refreshRoute = 0;
        entry.routeLabel = '';
        entry.adapter.hidden = true;
      }
      const now = performance.now();
      if (key && now >= entry.refreshRoute) {
        entry.routeRequest = ++request;
        entry.refreshRoute = now + 12000;
        requestRoute({ request, local: route.local, remote: route.remote });
      }

      const network = [];
      if (route?.type === 'direct') network.push('Прямое соединение');
      if (route?.type === 'relay') network.push(peer.orbitPeerIP ? 'Orbit Network' : 'Через ретранслятор');
      if (route?.protocol) network.push(route.protocol);
      if (route?.rtt != null) network.push('Задержка ' + route.rtt + ' мс');
      if (data?.loss != null) network.push('Потери ' + lossFormat.format(data.loss) + ' %');
      const screenLimit = data?.screenLimit === 'cpu' ? 'Показ экрана ограничен производительностью'
        : data?.screenLimit === 'bandwidth' ? 'Показ экрана ограничен пропускной способностью' : '';
      const values = [network.join(' · '),
        screenQualityCaption('Мой экран', data?.outgoingScreen),
        screenLimit,
        screenQualityCaption('Экран собеседника', data?.incomingScreen),
        screenQualityCaption('Моя камера', data?.outgoingCamera),
        screenQualityCaption('Камера собеседника', data?.incomingCamera)];
      entry.measurements = values.filter(Boolean).join('\n');
      const lines = entry.measurements ||
        (peer.recovering ? 'Восстанавливаем связь…' : peer.connected ? 'Собираем показатели…' : 'Ожидаем подключения…');
      if (entry.values.textContent !== lines) entry.values.textContent = lines;
    });
    copy.disabled = !caption && ![...elements.values()].some(entry => entry.measurements);
    timer = setTimeout(() => refresh(current), 1500);
  }

  button.addEventListener('click', () => {
    panel.hidden = !panel.hidden;
    button.setAttribute('aria-expanded', String(!panel.hidden));
    reset();
  });
  copy.addEventListener('click', () => {
    const report = qualityReportText(capture.hidden ? '' : capture.textContent, [...elements.values()]);
    if (report) requestCopy({ report });
  });
  document.addEventListener('visibilitychange', reset);
  window.addEventListener('pagehide', () => { generation++; clearTimeout(timer); });

  return message => {
    if (message.type === 'call-visibility') return reset();
    if (message.type === 'quality-report-copied') {
      if (!panel.hidden) copyStatus.textContent = message.ok ? 'Скопировано' : 'Не удалось скопировать. Попробуйте ещё раз.';
      return;
    }
    const entry = [...elements.values()].find(row => row.routeRequest === message.request);
    if (!entry || !entry.routeKey || panel.hidden || !visible()) return;
    entry.adapter.hidden = !message.adapter;
    entry.routeLabel = !message.adapter ? '' : (message.windowsRoute
      ? 'Маршрут Windows · ' : 'Интерфейс медиа · ') + message.adapter;
    entry.adapter.textContent = entry.routeLabel;
  };
}
