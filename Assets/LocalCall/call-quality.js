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

function peerCallQuality(report, peer, before) {
  const baseline = new Map();
  let rtt = null;
  let protocol = '';
  let received = 0;
  let lost = 0;
  const sample = stat => ({
    timestamp: stat.timestamp, framesEncoded: stat.framesEncoded, framesDecoded: stat.framesDecoded,
    bytesSent: stat.bytesSent, bytesReceived: stat.bytesReceived,
    packetsReceived: stat.packetsReceived, packetsLost: stat.packetsLost
  });
  for (const stat of report.values()) {
    if (stat.type === 'transport') {
      const pair = report.get(stat.selectedCandidatePairId);
      rtt ??= callStatNumber(pair?.currentRoundTripTime);
      const selectedProtocol = report.get(pair?.localCandidateId)?.protocol;
      if (selectedProtocol === 'udp' || selectedProtocol === 'tcp') protocol = selectedProtocol.toUpperCase();
    }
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
  return {
    protocol,
    rtt: rtt === null ? null : Math.round(rtt * 1000),
    loss: received + lost > 0 ? lost * 100 / (received + lost) : null,
    outgoingScreen: metrics(peer.screenSender, false, true),
    incomingScreen: metrics(peer.screenSender, peer.remote.screen, false),
    outgoingCamera: metrics(peer.cameraSender, false, true),
    incomingCamera: metrics(peer.cameraSender, peer.remote.camera, false),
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

function bindCallQuality(button, panel, list, capture, empty, members, source) {
  const previous = new Map();
  const elements = new Map();
  let generation = 0;
  let timer;

  function reset() {
    clearTimeout(timer);
    generation++;
    previous.clear();
    elements.clear();
    list.replaceChildren();
    capture.hidden = true;
    empty.hidden = false;
    if (!panel.hidden && !document.hidden) void refresh(generation);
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
    if (current !== generation || panel.hidden || document.hidden) return;
    const track = source();
    const settings = track?.getSettings();
    const caption = screenQualityCaption('Захват экрана', { width: settings?.width, height: settings?.height, fps: settings?.frameRate });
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
      if (data) previous.set(peer, data.baseline);
      else previous.delete(peer);
      let entry = elements.get(peer);
      if (!entry) {
        const row = document.createElement('li');
        row.className = 'quality-row';
        const name = document.createElement('strong');
        name.textContent = peer.name;
        const values = document.createElement('div');
        row.append(name, values);
        list.append(row);
        entry = { row, values };
        elements.set(peer, entry);
      }
      const network = [];
      if (data?.protocol) network.push(data.protocol);
      if (data?.rtt != null) network.push('Задержка ' + data.rtt + ' мс');
      if (data?.loss != null) network.push('Потери ' + lossFormat.format(data.loss) + ' %');
      const values = [network.join(' · '),
        screenQualityCaption('Мой экран', data?.outgoingScreen),
        screenQualityCaption('Экран собеседника', data?.incomingScreen),
        screenQualityCaption('Моя камера', data?.outgoingCamera),
        screenQualityCaption('Камера собеседника', data?.incomingCamera)];
      const lines = values.filter(Boolean).join('\n') ||
        (peer.recovering ? 'Восстанавливаем связь…' : peer.connected ? 'Собираем показатели…' : 'Ожидаем подключения…');
      if (entry.values.textContent !== lines) entry.values.textContent = lines;
    });
    timer = setTimeout(() => refresh(current), 1500);
  }

  button.addEventListener('click', () => {
    panel.hidden = !panel.hidden;
    button.setAttribute('aria-expanded', String(!panel.hidden));
    reset();
  });
  document.addEventListener('visibilitychange', reset);
  window.addEventListener('pagehide', () => { generation++; clearTimeout(timer); });
}
