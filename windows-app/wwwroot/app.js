(() => {
  const camImg = document.getElementById('camImg');
  const baselineImg = document.getElementById('baselineImg');
  const placeholder = document.getElementById('placeholder');
  const placeholderTitle = document.getElementById('placeholderTitle');
  const placeholderSub = document.getElementById('placeholderSub');
  const liveBadge = document.getElementById('liveBadge');
  const hostTitle = document.getElementById('hostTitle');
  const subInfo = document.getElementById('subInfo');
  const fpsVal = document.getElementById('fpsVal');
  const resVal = document.getElementById('resVal');
  const rlAccTop = document.getElementById('rlAccTop');
  const viewerCountVal = document.getElementById('viewerCountVal');

  const unlockScreen = document.getElementById('unlockScreen');
  const unlockSlug = document.getElementById('unlockSlug');
  const unlockForm = document.getElementById('unlockForm');
  const pinInput = document.getElementById('pinInput');
  const pinError = document.getElementById('pinError');
  const unlockBtn = document.getElementById('unlockBtn');

  const sortBtn = document.getElementById('sortBtn');
  const analyzeBtn = document.getElementById('analyzeBtn');
  const zoomOutBtn = document.getElementById('zoomOutBtn');
  const zoomResetBtn = document.getElementById('zoomResetBtn');
  const zoomInBtn = document.getElementById('zoomInBtn');
  const fitBtn = document.getElementById('fitBtn');
  const baselineBtn = document.getElementById('baselineBtn');
  const snapBtn = document.getElementById('snapBtn');
  const fullBtn = document.getElementById('fullBtn');
  const stage = document.getElementById('stage');
  const camWrap = document.getElementById('camWrap');
  const roiBox = document.getElementById('roiBox');
  const roiLabel = document.getElementById('roiLabel');
  const simpleSetEmptyBtn = document.getElementById('simpleSetEmptyBtn');
  const webBinWarn = document.getElementById('webBinWarn');
  const webBinWarnText = document.getElementById('webBinWarnText');
  const webFixBinsBtn = document.getElementById('webFixBinsBtn');

  const sIr = document.getElementById('sIr');
  const sProx = document.getElementById('sProx');
  const sRainAo = document.getElementById('sRainAo');
  const sRainDo = document.getElementById('sRainDo');
  const sLid = document.getElementById('sLid');
  const sPos = document.getElementById('sPos');
  const sLed = document.getElementById('sLed');
  const sStations = document.getElementById('sStations');
  const fsmBadge = document.getElementById('fsmBadge');

  const decisionClassBadge = document.getElementById('decisionClassBadge');
  const decisionReason = document.getElementById('decisionReason');
  const vDryPct = document.getElementById('vDryPct');
  const vWetPct = document.getElementById('vWetPct');
  const vMetalPct = document.getElementById('vMetalPct');
  const vDryFill = document.getElementById('vDryFill');
  const vWetFill = document.getElementById('vWetFill');
  const vMetalFill = document.getElementById('vMetalFill');
  const diffOcc = document.getElementById('diffOcc');
  const diffSpec = document.getElementById('diffSpec');
  const diffMet = document.getElementById('diffMet');

  const rlVerBadge = document.getElementById('rlVerBadge');
  const rlTotalEp = document.getElementById('rlTotalEp');
  const rlCumRew = document.getElementById('rlCumRew');
  const rlAcc = document.getElementById('rlAcc');
  const rlEps = document.getElementById('rlEps');
  const rewardSpark = document.getElementById('rewardSpark');
  const historyBody = document.getElementById('historyBody');

  const viewerScreen = document.getElementById('viewerScreen');
  const simpleViewBtn = document.getElementById('simpleViewBtn');
  const detailedViewBtn = document.getElementById('detailedViewBtn');
  const simpleCard = document.getElementById('simpleCard');
  const simpleDetectBox = document.getElementById('simpleDetectBox');
  const simpleItemStatus = document.getElementById('simpleItemStatus');
  const simpleItemReason = document.getElementById('simpleItemReason');
  const simpleTypeBox = document.getElementById('simpleTypeBox');
  const simpleConfBadge = document.getElementById('simpleConfBadge');
  const simpleGarbageType = document.getElementById('simpleGarbageType');
  const simpleTypeReason = document.getElementById('simpleTypeReason');

  const pathParts = location.pathname.split('/').filter(Boolean);
  const slug = pathParts[0] || 'dashboard';
  const tokenKey = `prpwa_token_${slug}`;
  const clientIdKey = 'prpwa_viewer_id';
  let viewerId = sessionStorage.getItem(clientIdKey);
  if (!viewerId) {
    viewerId = 'v_' + Math.random().toString(36).slice(2, 10);
    sessionStorage.setItem(clientIdKey, viewerId);
  }

  let authToken = sessionStorage.getItem(tokenKey) || '';
  let pinRequired = false;
  let streamActive = false;
  let hostOnline = false;
  let fillMode = false;
  let showBaselineRef = false;
  let simpleMode = (localStorage.getItem('prpwa_view_mode') === 'simple');

  function applyViewMode() {
    viewerScreen.classList.toggle('simple-mode', simpleMode);
    simpleCard.classList.toggle('hidden', !simpleMode);
    simpleViewBtn.classList.toggle('active', simpleMode);
    detailedViewBtn.classList.toggle('active', !simpleMode);
    localStorage.setItem('prpwa_view_mode', simpleMode ? 'simple' : 'detailed');
  }
  simpleViewBtn.addEventListener('click', () => { simpleMode = true; applyViewMode(); });
  detailedViewBtn.addEventListener('click', () => { simpleMode = false; applyViewMode(); });
  applyViewMode();
  let zoomScale = 1.0;
  let currentObjectUrl = null;
  let lastBlob = null;
  let frameCounter = 0;
  let windowStart = performance.now();
  let fetchInFlight = false;

  function authHeaders(extra = {}) {
    const h = { ...extra };
    if (authToken) h['Authorization'] = 'Bearer ' + authToken;
    return h;
  }

  function setStatus(stateText, badgeClass, title, sub) {
    liveBadge.textContent = stateText;
    liveBadge.className = 'badge ' + badgeClass;
    if (title) placeholderTitle.textContent = title;
    if (sub) placeholderSub.textContent = sub;
  }

  function showUnlock(show) {
    unlockSlug.textContent = '/' + slug;
    if (show) {
      unlockScreen.classList.remove('hidden');
      pinInput.focus();
    } else {
      unlockScreen.classList.add('hidden');
    }
  }

  async function pollStatus() {
    try {
      const res = await fetch(`/api/status?viewerId=${encodeURIComponent(viewerId)}&_=${Date.now()}`, { headers: authHeaders() });
      if (!res.ok) throw new Error('Host returned ' + res.status);
      const data = await res.json();

      hostOnline = true;
      pinRequired = !!data.pinProtected;
      streamActive = !!data.streamActive;

      hostTitle.textContent = data.hostName ? `${data.hostName} • Smart Waste AI` : 'PRPWA Smart Waste AI';
      subInfo.textContent = `Open Wi-Fi: PRPWA_P • http://${data.hostDomain || 'prpwa'}.lan/${data.routeSlug || slug}`;
      viewerCountVal.textContent = data.activeViewers ?? 1;

      if (pinRequired && !data.authorized) {
        authToken = '';
        sessionStorage.removeItem(tokenKey);
        showUnlock(true);
        setStatus('LOCKED', 'paused', 'Viewer PIN Required', 'Enter the PIN set by the Windows Host.');
        return;
      }

      showUnlock(false);

      if (!streamActive) {
        camImg.classList.add('hidden');
        placeholder.classList.remove('hidden');
        setStatus('PAUSED', 'paused', 'Stream Paused', 'Waiting for host to resume camera streaming.');
      } else if (camImg.classList.contains('hidden')) {
        setStatus('CONNECTING', '', 'Waiting for Camera Frames...', data.cameraStatus || 'Receiving live frames.');
      } else {
        setStatus('LIVE', 'live');
      }
    } catch {
      hostOnline = false;
      streamActive = false;
      camImg.classList.add('hidden');
      placeholder.classList.remove('hidden');
      setStatus('OFFLINE', 'offline', 'Host Offline', 'Waiting for Windows PRPWA Host App over USB...');
    }
  }

  async function pollDashboard() {
    if (!hostOnline || (pinRequired && !authToken)) return;
    try {
      const res = await fetch(`/api/dashboard?_=${Date.now()}`, { headers: authHeaders() });
      if (!res.ok) return;
      const d = await res.json();
      renderSensors(d.sensors || {}, d.stationCount ?? 0);
      renderVisionAndDecision(d.vision, d.decision);
      renderSimplePanel(d);
      renderRoiBox(d.vision, d.decision);
      renderRl(d.rl);
      renderHistory(d.history || []);
    } catch { }
  }

  function renderRoiBox(v, dec) {
    if (!v || !v.hasRoi || camImg.classList.contains('hidden') || !camImg.naturalWidth) {
      roiBox.classList.add('hidden');
      return;
    }
    const wrapRect = camWrap.getBoundingClientRect();
    const imgRatio = camImg.naturalWidth / camImg.naturalHeight;
    const boxRatio = wrapRect.width / Math.max(1, wrapRect.height);
    let drawW = wrapRect.width, drawH = wrapRect.height, offX = 0, offY = 0;
    if (!fillMode) {
      if (imgRatio > boxRatio) {
        drawH = wrapRect.width / imgRatio;
        offY = (wrapRect.height - drawH) * 0.5;
      } else {
        drawW = wrapRect.height * imgRatio;
        offX = (wrapRect.width - drawW) * 0.5;
      }
    }
    const cls = (dec?.action || 'DRY').toLowerCase();
    roiBox.className = 'roi-box ' + (cls === 'wet' ? 'wet' : cls === 'metal' ? 'metal' : 'dry');
    roiBox.style.left = `${offX + (v.roiX || 0) * drawW}px`;
    roiBox.style.top = `${offY + (v.roiY || 0) * drawH}px`;
    roiBox.style.width = `${Math.max(18, (v.roiWidth || 0) * drawW)}px`;
    roiBox.style.height = `${Math.max(18, (v.roiHeight || 0) * drawH)}px`;
    roiLabel.textContent = `${(dec?.action || 'DRY').toUpperCase()} • ${v.focalRegion || 'ROI'}`;
  }

  function renderSimplePanel(d) {
    const det = !!d.itemDetected;
    simpleDetectBox.classList.toggle('detected', det);
    simpleItemStatus.textContent = d.itemDetectedStatus || (det ? 'ITEM DETECTED' : 'NO ITEM DETECTED');
    simpleItemReason.textContent = d.itemDetectedReason || '';

    if (d.binCollisionWarning) {
      webBinWarn.classList.remove('hidden');
      webBinWarnText.textContent = d.binCollisionWarning;
    } else {
      webBinWarn.classList.add('hidden');
    }

    const dec = d.decision || {};
    const cls = (dec.action || 'DRY').toUpperCase();
    const clsLower = cls === 'WET' ? 'wet' : cls === 'METAL' ? 'metal' : 'dry';
    simpleTypeBox.className = 'simple-type-box ' + clsLower;
    simpleGarbageType.textContent = cls;
    simpleGarbageType.className = 'hero-type ' + clsLower;
    simpleConfBadge.textContent = dec.confidence != null ? `${Math.round(dec.confidence * 100)}%` : '—';
    simpleTypeReason.textContent = dec.reason || 'Waiting for classification...';
  }

  function renderSensors(s, stations) {
    sIr.textContent = s.ir ? 'OBJECT DETECTED' : 'Clear';
    sIr.className = s.ir ? 'alert' : '';
    sProx.textContent = s.prox ? 'METAL DETECTED' : 'None';
    sProx.className = s.prox ? 'alert' : '';

    const drop = Math.max(0, (s.rainBase ?? 4095) - (s.rainAo ?? 4095));
    sRainAo.textContent = `${s.rainAo ?? 4095} / ${s.rainBase ?? 4095} (Δ-${drop})`;
    sRainAo.className = s.rainWet ? 'alert' : '';

    sRainDo.textContent = s.rainDo ? 'WET (LOW)' : 'Dry';
    sRainDo.className = s.rainWet ? 'alert' : '';

    const lid = s.lid ?? 112;
    sLid.textContent = `${lid}° (${lid <= 15 ? 'OPEN' : 'CLOSED'})`;
    sPos.textContent = `Step ${s.pos ?? 0} (${s.activeBin || 'DRY'})`;

    const ledMap = { 0: 'DRY LED (47)', 1: 'WET LED (48)', 2: 'METAL LED (45)' };
    sLed.textContent = ledMap[s.led] || 'OFF';
    sStations.textContent = stations;
    fsmBadge.textContent = s.state || 'IDLE';
  }

  function renderVisionAndDecision(v, dec) {
    if (v) {
      const dP = Math.round((v.dryProb || 0) * 100);
      const wP = Math.round((v.wetProb || 0) * 100);
      const mP = Math.round((v.ewasteMetalProb || 0) * 100);
      vDryPct.textContent = `${dP}%`; vDryFill.style.width = `${dP}%`;
      vWetPct.textContent = `${wP}%`; vWetFill.style.width = `${wP}%`;
      vMetalPct.textContent = `${mP}%`; vMetalFill.style.width = `${mP}%`;

      diffOcc.textContent = `Occupancy: ${Math.round((v.visualChangeRatio || 0) * 100)}%`;
      diffSpec.textContent = `Specular: ${Math.round((v.wetSpecular || 0) * 100)}%`;
      diffMet.textContent = `Metallic: ${Math.round((v.metallicSheen || 0) * 100)}%`;
    }
    if (dec) {
      const cls = (dec.action || 'DRY').toUpperCase();
      decisionClassBadge.textContent = cls;
      decisionClassBadge.className = 'badge ' + (cls === 'WET' ? 'wet' : cls === 'METAL' ? 'metal' : 'dry');
      decisionReason.textContent = dec.reason || '';
    }
  }

  function renderRl(rl) {
    if (!rl) return;
    rlVerBadge.textContent = `Policy v${rl.policyVersion || 1}`;
    rlTotalEp.textContent = rl.totalEpisodes ?? 0;
    const cum = Number(rl.cumulativeReward || 0);
    rlCumRew.textContent = (cum >= 0 ? '+' : '') + cum.toFixed(2);
    const accStr = (rl.totalEpisodes > 0) ? `${Number(rl.accuracyPercent || 0).toFixed(1)}%` : '—';
    rlAcc.textContent = accStr;
    rlAccTop.textContent = accStr;
    rlEps.textContent = `${Number(rl.epsilon || 0).toFixed(3)} / ${Number(rl.learningRate || 0).toFixed(3)}`;

    const pts = rl.recentRewards || [];
    if (pts.length === 0) {
      rewardSpark.innerHTML = '';
      return;
    }
    const w = 300, h = 60;
    const minVal = Math.min(-1.2, ...pts);
    const maxVal = Math.max(1.2, ...pts);
    const span = Math.max(0.1, maxVal - minVal);
    const zeroY = h - ((0 - minVal) / span) * (h - 10) - 5;
    const coords = pts.map((val, idx) => {
      const x = pts.length === 1 ? w / 2 : (idx / (pts.length - 1)) * (w - 12) + 6;
      const y = h - ((val - minVal) / span) * (h - 10) - 5;
      return `${x.toFixed(1)},${y.toFixed(1)}`;
    }).join(' ');
    rewardSpark.innerHTML = `
      <line x1="0" y1="${zeroY.toFixed(1)}" x2="${w}" y2="${zeroY.toFixed(1)}" stroke="#1e293b" stroke-dasharray="3,3" stroke-width="1"/>
      <polyline fill="none" stroke="#10b981" stroke-width="2.2" points="${coords}"/>`;
  }

  function renderHistory(items) {
    if (!items || items.length === 0) {
      historyBody.innerHTML = '<tr><td colspan="7" class="muted">No sorting events recorded yet.</td></tr>';
      return;
    }
    historyBody.innerHTML = items.slice(0, 12).map(ep => {
      const t = new Date(ep.timestampUtc).toLocaleTimeString();
      const s = ep.sensors || {};
      const sensorTag = [
        s.prox ? 'METAL' : '',
        s.rainWet ? 'WET' : '',
        s.ir ? 'IR' : ''
      ].filter(Boolean).join('+') || 'NONE';
      const rew = Number(ep.netReward || 0);
      const rewStr = (rew >= 0 ? '+' : '') + rew.toFixed(2);
      const fbLabel = ep.humanFeedback ? `<span class="badge live">${ep.humanFeedback}: ${ep.trueClass || ''}</span>` : '';
      return `<tr>
        <td>${t}</td>
        <td>${ep.triggerSource || 'AUTO'}</td>
        <td>${sensorTag}</td>
        <td><b>${ep.predictedClass}</b></td>
        <td><span class="badge ${(ep.executedClass || 'DRY').toLowerCase()}">${ep.executedClass}</span></td>
        <td style="color:${rew >= 0 ? '#34d399' : '#f87171'};font-family:Consolas">${rewStr}</td>
        <td>
          ${fbLabel}
          <button class="btn btn-xs btn-emerald" onclick="window.__fb('${ep.episodeId}',true,'')">✓ +1</button>
          <button class="btn btn-xs btn-ghost" onclick="window.__fb('${ep.episodeId}',false,'DRY')">DRY</button>
          <button class="btn btn-xs btn-ghost" onclick="window.__fb('${ep.episodeId}',false,'WET')">WET</button>
          <button class="btn btn-xs btn-ghost" onclick="window.__fb('${ep.episodeId}',false,'METAL')">METAL</button>
        </td>
      </tr>`;
    }).join('');
  }

  window.__fb = async (episodeId, correct, trueClass) => {
    try {
      await fetch('/api/feedback', {
        method: 'POST',
        headers: authHeaders({ 'Content-Type': 'application/json' }),
        body: JSON.stringify({ episodeId, correct, trueClass })
      });
      await pollDashboard();
    } catch { }
  };

  async function sendCtrl(cmd, arg = null) {
    try {
      await fetch('/api/control', {
        method: 'POST',
        headers: authHeaders({ 'Content-Type': 'application/json' }),
        body: JSON.stringify({ cmd, arg })
      });
      await pollDashboard();
    } catch { }
  }

  async function frameLoop() {
    if (hostOnline && streamActive && (!pinRequired || authToken) && !fetchInFlight) {
      fetchInFlight = true;
      try {
        const res = await fetch(`/api/frame.jpg?v=${encodeURIComponent(viewerId)}&_=${Date.now()}`, {
          headers: authHeaders(),
          cache: 'no-store'
        });
        if (res.status === 401) {
          authToken = '';
          sessionStorage.removeItem(tokenKey);
          showUnlock(true);
        } else if (res.ok) {
          const blob = await res.blob();
          if (blob.size > 100) {
            lastBlob = blob;
            const nextUrl = URL.createObjectURL(blob);
            const prevUrl = currentObjectUrl;
            currentObjectUrl = nextUrl;
            camImg.onload = () => {
              if (prevUrl) URL.revokeObjectURL(prevUrl);
              camImg.classList.remove('hidden');
              placeholder.classList.add('hidden');
              resVal.textContent = `${camImg.naturalWidth}x${camImg.naturalHeight}`;
              frameCounter++;
              const elapsed = (performance.now() - windowStart) / 1000;
              if (elapsed >= 1.0) {
                fpsVal.textContent = (frameCounter / elapsed).toFixed(1);
                frameCounter = 0;
                windowStart = performance.now();
              }
              setStatus('LIVE', 'live');
            };
            camImg.src = nextUrl;
          }
        }
      } catch {
      } finally {
        fetchInFlight = false;
      }
    }
    setTimeout(frameLoop, 45);
  }

  document.querySelectorAll('[data-cmd]').forEach(btn => {
    btn.addEventListener('click', () => sendCtrl(btn.dataset.cmd));
  });
  sortBtn.addEventListener('click', () => sendCtrl('sort_now'));
  analyzeBtn.addEventListener('click', () => sendCtrl('analyze_now'));
  simpleSetEmptyBtn?.addEventListener('click', () => sendCtrl('capture_cam_baseline'));
  webFixBinsBtn?.addEventListener('click', () => sendCtrl('reset_bins'));

  unlockForm.addEventListener('submit', async (e) => {
    e.preventDefault();
    const pin = pinInput.value.trim();
    if (!pin) return;
    unlockBtn.disabled = true;
    pinError.classList.add('hidden');
    try {
      const res = await fetch('/api/verify', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ pin, viewerId })
      });
      const data = await res.json();
      if (!res.ok || !data.token) throw new Error(data.error || 'Incorrect PIN');
      authToken = data.token;
      sessionStorage.setItem(tokenKey, authToken);
      pinInput.value = '';
      showUnlock(false);
      await pollStatus();
      await pollDashboard();
    } catch (err) {
      pinError.textContent = err.message || 'Verification failed';
      pinError.classList.remove('hidden');
    } finally {
      unlockBtn.disabled = false;
    }
  });

  function applyZoom() {
    camWrap.style.transform = `scale(${zoomScale.toFixed(2)})`;
    zoomResetBtn.textContent = `${Math.round(zoomScale * 100)}%`;
  }
  zoomOutBtn.addEventListener('click', () => { zoomScale = Math.max(0.5, zoomScale - 0.15); applyZoom(); });
  zoomResetBtn.addEventListener('click', () => { zoomScale = 1.0; applyZoom(); });
  zoomInBtn.addEventListener('click', () => { zoomScale = Math.min(3.0, zoomScale + 0.15); applyZoom(); });
  fitBtn.addEventListener('click', () => {
    fillMode = !fillMode;
    camImg.classList.toggle('fill', fillMode);
    fitBtn.textContent = fillMode ? 'Fill' : 'Fit';
  });
  baselineBtn.addEventListener('click', () => {
    showBaselineRef = !showBaselineRef;
    baselineImg.classList.toggle('hidden', !showBaselineRef);
    if (showBaselineRef) baselineImg.src = `/api/baseline.jpg?token=${encodeURIComponent(authToken)}&_=${Date.now()}`;
  });
  snapBtn.addEventListener('click', () => {
    if (!lastBlob) return;
    const a = document.createElement('a');
    a.href = URL.createObjectURL(lastBlob);
    a.download = `prpwa_waste_${Date.now()}.jpg`;
    a.click();
    setTimeout(() => URL.revokeObjectURL(a.href), 1500);
  });
  fullBtn.addEventListener('click', () => {
    if (!document.fullscreenElement) stage.requestFullscreen?.();
    else document.exitFullscreen?.();
  });

  pollStatus().then(pollDashboard);
  setInterval(pollStatus, 1800);
  setInterval(pollDashboard, 550);
  frameLoop();
})();
