(() => {
  'use strict';

  // ==================== DUAL CROSS-PLATFORM RPC BRIDGE (WebView2 on Windows + Photino on Linux) ====================
  let rpcSeq = 0;
  const pendingRpc = new Map();

  function dispatchIncomingMessage(raw) {
    let msg = raw;
    if (typeof raw === 'string') {
      try { msg = JSON.parse(raw); } catch { return; }
    }
    if (!msg || typeof msg !== 'object') return;
    if (msg.type === 'rpcResponse' && msg.id && pendingRpc.has(msg.id)) {
      const { resolve, reject } = pendingRpc.get(msg.id);
      pendingRpc.delete(msg.id);
      if (msg.ok) resolve(msg.data);
      else reject(new Error(msg.error || 'Bridge error'));
    } else if (msg.type === 'stateUpdate') {
      handleStatePush(msg.payload);
    } else if (msg.type === 'windowStateChanged') {
      updateMaxIcon(!!msg.payload?.isMaximized);
    } else if (msg.type === 'navigateToBuilder') {
      const mode = msg.payload?.mode || 'study';
      selectBuilderMode(mode);
      switchView('builder');
    } else if (msg.type === 'updateDownloadProgress') {
      const pct = Math.max(0, Math.min(100, msg.payload?.percent || 0));
      $('updateProgressWrap').classList.remove('hidden');
      $('updateProgressFill').style.width = `${pct}%`;
      $('updateProgressLabel').textContent = msg.payload?.status || `Downloading (${pct}%)...`;
    } else if (msg.type === 'showWakeUpGate') {
      syncWebWakeUpGateSkipUi(msg.payload?.dailySkipQuota || state.status?.dailySkipQuota);
      $('gateSkipPanel').classList.add('hidden');
      $('wakeUpGateModal').classList.remove('hidden');
    }
  }

  const bridge = {
    call(action, payload = {}) {
      return new Promise((resolve, reject) => {
        const id = 'rpc_' + (++rpcSeq);
        const envelope = { id, action, payload };
        if (window.chrome && window.chrome.webview) {
          pendingRpc.set(id, { resolve, reject });
          window.chrome.webview.postMessage(envelope);
        } else if (window.external && typeof window.external.sendMessage === 'function') {
          pendingRpc.set(id, { resolve, reject });
          window.external.sendMessage(JSON.stringify(envelope));
        } else {
          reject(new Error('Desktop bridge unavailable.'));
        }
      });
    }
  };

  if (window.chrome && window.chrome.webview) {
    window.chrome.webview.addEventListener('message', (ev) => dispatchIncomingMessage(ev.data));
  } else if (window.external && typeof window.external.receiveMessage === 'function') {
    window.external.receiveMessage((msg) => dispatchIncomingMessage(msg));
  }

  // ==================== STATE ====================
  const state = {
    activeView: 'dashboard',
    navHistory: ['dashboard'],
    navIndex: 0,
    connected: false,
    status: null,
    browserGuard: null,
    idleTelemetry: null,
    appRules: [],
    domainRules: [],
    pendingNewApps: [],
    activeCategoryTab: 'study',
    usagePeriodDays: 1,
    lastReleaseUrl: null,
    lastDownloadAssetUrl: null,
    updateCheckExecuted: false,
    // 3-Mode Session Builder state
    builderMode: 'study', // 'study' | 'work' | 'gaming'
    totalFocusMinutes: 240,
    breakCount: 2,
    breakDuration: 15,
    blocks: [], // [{ kind: 'study' | 'break', minutes: number }]
    selectedBlockIdx: -1
  };

  const ROUTE_TITLES = {
    dashboard: 'Dashboard',
    builder: 'Session Builder',
    usage: 'Usage & Activity',
    categories: 'Categories & 24/7 Lists',
    wakeup: 'Wake-Up & Idle',
    settings: 'Settings & Cleanup'
  };

  const $ = (id) => document.getElementById(id);

  // ==================== TOAST & MODAL ====================
  let toastTimer = null;
  function showToast(text) {
    const el = $('toastBanner');
    el.textContent = text;
    el.classList.remove('hidden');
    clearTimeout(toastTimer);
    toastTimer = setTimeout(() => el.classList.add('hidden'), 3200);
  }

  function showConfirmModal(title, body, okLabel) {
    return new Promise((resolve) => {
      $('confirmTitle').textContent = title;
      $('confirmBody').textContent = body;
      $('confirmOk').textContent = okLabel || 'Confirm';
      $('confirmModal').classList.remove('hidden');

      const cleanup = (result) => {
        $('confirmModal').classList.add('hidden');
        $('confirmOk').onclick = null;
        $('confirmCancel').onclick = null;
        resolve(result);
      };
      $('confirmOk').onclick = () => cleanup(true);
      $('confirmCancel').onclick = () => cleanup(false);
    });
  }

  // ==================== FORMATTING HELPERS ====================
  function parseTimeSpanSeconds(ts) {
    if (!ts) return 0;
    if (typeof ts === 'number') return Math.max(0, Math.floor(ts));
    // .NET TimeSpan string: "d.hh:mm:ss.fffffff" or "hh:mm:ss"
    const s = String(ts);
    const parts = s.split(':');
    if (parts.length < 3) return 0;
    let days = 0;
    let hours = 0;
    if (parts[0].includes('.')) {
      const dh = parts[0].split('.');
      days = parseInt(dh[0], 10) || 0;
      hours = parseInt(dh[1], 10) || 0;
    } else {
      hours = parseInt(parts[0], 10) || 0;
    }
    const mins = parseInt(parts[1], 10) || 0;
    const secs = Math.floor(parseFloat(parts[2]) || 0);
    return Math.max(0, days * 86400 + hours * 3600 + mins * 60 + secs);
  }

  function formatHhMmSs(totalSecs) {
    const s = Math.max(0, Math.floor(totalSecs));
    const h = Math.floor(s / 3600);
    const m = Math.floor((s % 3600) / 60);
    const sec = s % 60;
    return `${String(h).padStart(2, '0')}:${String(m).padStart(2, '0')}:${String(sec).padStart(2, '0')}`;
  }

  function formatHm(totalSecs) {
    const s = Math.max(0, Math.floor(totalSecs));
    if (s > 0 && s < 60) return '<1m';
    const totalMin = Math.floor(s / 60);
    const h = Math.floor(totalMin / 60);
    const m = totalMin % 60;
    return `${h}h ${String(m).padStart(2, '0')}m`;
  }

  function formatMinsHuman(mins) {
    const h = Math.floor(mins / 60);
    const m = mins % 60;
    if (h === 0) return `${m}m`;
    if (m === 0) return `${h}h 00m`;
    return `${h}h ${String(m).padStart(2, '0')}m`;
  }

  function escHtml(str) {
    return String(str ?? '').replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
  }

  // ==================== WINDOW CONTROLS & NAVIGATION ====================
  $('btnWinMin').onclick = () => bridge.call('window.minimize').catch(() => {});
  $('btnWinMax').onclick = () => bridge.call('window.toggleMaximize').catch(() => {});
  $('btnWinClose').onclick = () => bridge.call('window.closeToTray').catch(() => {});
  $('topbarDrag').addEventListener('mousedown', (e) => {
    if (e.button === 0 && e.detail === 1) bridge.call('window.startDrag').catch(() => {});
  });
  $('topbarDrag').addEventListener('dblclick', () => bridge.call('window.toggleMaximize').catch(() => {}));
  $('btnOpenWizard').onclick = () => bridge.call('window.openWizard').catch(() => {});

  function updateMaxIcon(isMax) {
    $('iconWinMax').innerHTML = isMax
      ? '<rect x="4.5" y="2.5" width="8" height="8" rx="1.2"/><path d="M3 5.5V12a1 1 0 0 0 1 1h6.5"/>'
      : '<rect x="3.5" y="3.5" width="9" height="9" rx="1.6"/>';
  }

  // Collapsible Sidebar (Logo click, Toggle Icon click, Ctrl+B, persisted in localStorage)
  function setSidebarCollapsed(collapsed) {
    $('appSidebar').classList.toggle('collapsed', collapsed);
    try { localStorage.setItem('enkrateia_sidebar_collapsed', collapsed ? '1' : '0'); } catch {}
  }
  function toggleSidebar() {
    setSidebarCollapsed(!$('appSidebar').classList.contains('collapsed'));
  }
  $('btnBrandToggleSidebar').onclick = toggleSidebar;
  document.addEventListener('keydown', (e) => {
    if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'b') {
      e.preventDefault();
      toggleSidebar();
    }
  });
  try {
    if (localStorage.getItem('enkrateia_sidebar_collapsed') === '1') setSidebarCollapsed(true);
  } catch {}

  function updateHistoryButtons() {
    $('btnNavBack').disabled = state.navIndex <= 0;
    $('btnNavForward').disabled = state.navIndex >= state.navHistory.length - 1;
  }

  function switchView(viewName, recordHistory = true) {
    if (recordHistory && state.activeView !== viewName) {
      state.navHistory = state.navHistory.slice(0, state.navIndex + 1);
      state.navHistory.push(viewName);
      state.navIndex = state.navHistory.length - 1;
    }
    state.activeView = viewName;
    $('topbarRoute').textContent = ROUTE_TITLES[viewName] || 'Dashboard';
    document.querySelectorAll('.nav-item').forEach((btn) => {
      btn.classList.toggle('active', btn.dataset.view === viewName);
    });
    document.querySelectorAll('.view').forEach((sec) => {
      sec.classList.toggle('active', sec.id === `view-${viewName}`);
    });
    updateHistoryButtons();

    // Defer background IPC data refreshes until after the 0ms view switch paints.
    if (viewName === 'usage') setTimeout(() => loadUsageAnalytics(), 0);
    if (viewName === 'categories') setTimeout(() => loadCategoriesData(), 0);
  }

  $('btnNavBack').onclick = () => {
    if (state.navIndex > 0) {
      state.navIndex--;
      switchView(state.navHistory[state.navIndex], false);
    }
  };
  $('btnNavForward').onclick = () => {
    if (state.navIndex < state.navHistory.length - 1) {
      state.navIndex++;
      switchView(state.navHistory[state.navIndex], false);
    }
  };
  $('btnQuickSearch').onclick = () => {
    switchView('dashboard');
    setTimeout(() => {
      const inp = $('dashDomainCheckInput');
      if (inp) { inp.focus(); inp.select(); }
    }, 60);
  };

  const navListEl = document.querySelector('.nav-list');
  if (navListEl) {
    navListEl.addEventListener('dragstart', (e) => e.preventDefault());
    navListEl.addEventListener('click', (e) => {
      const btn = e.target.closest('.nav-item[data-view]');
      if (btn && btn.dataset.view) {
        switchView(btn.dataset.view);
      }
    });
  }
  $('btnQuickBuild').onclick = () => switchView('builder');

  // ==================== LIVE STATE PUSH ====================
  function handleStatePush(payload) {
    if (!payload) return;
    state.connected = !!payload.connected;
    state.status = payload.status || null;
    state.browserGuard = payload.browserGuard || null;
    state.idleTelemetry = payload.idleTelemetry || null;
    renderLiveStatus();
  }

  function renderLiveStatus() {
    const dot = $('serviceDot');
    const txt = $('serviceStatusText');
    dot.classList.toggle('online', state.connected);
    dot.classList.toggle('offline', !state.connected);
    txt.textContent = state.connected ? 'EnkrateiaService Online' : 'Service Reconnecting...';

    if (state.browserGuard) {
      const bg = state.browserGuard;
      $('browserGuardSidebarText').textContent = `Browser Guard: ${bg.monitoredCount} active (${bg.detectedCount} on PC)`;
      const list = bg.detectedList && bg.detectedList.length ? bg.detectedList.join(', ') : 'built-in profiles';
      $('dashBrowserGuardDetail').textContent = `Universal Browser Guard (${bg.monitoredCount} monitored) • On PC: ${list}`;
    }

    const s = state.status;
    if (!s) return;

    const st = String(s.state || 'idle').toLowerCase();
    const isIdle = st === 'idle' && !s.isLockoutActive;
    const mode = String(s.activeSessionMode || '').toLowerCase();

    // Pending badge
    const pending = s.pendingNewAppsCount || 0;
    const navBadge = $('navPendingBadge');
    const tabCount = $('tabPendingCount');
    navBadge.textContent = pending;
    tabCount.textContent = pending;
    navBadge.classList.toggle('hidden', pending <= 0);
    tabCount.classList.toggle('hidden', pending <= 0);

    // Mode pill
    const modePill = $('dashModePill');
    modePill.className = 'mode-pill';
    if (isIdle) {
      modePill.textContent = 'IDLE';
      modePill.classList.add('mode-idle');
    } else if (mode === 'work') {
      modePill.textContent = 'WORK MODE';
      modePill.classList.add('mode-work');
    } else if (mode === 'gaming') {
      modePill.textContent = 'TIMED GAMING';
      modePill.classList.add('mode-gaming');
    } else {
      modePill.textContent = 'STUDY MODE';
      modePill.classList.add('mode-study');
    }

    // State pill
    const statePill = $('dashStatePill');
    statePill.className = 'state-pill';
    if (st === 'studylocked') {
      statePill.textContent = mode === 'work' ? 'WORK LOCKED' : 'STUDY LOCKED';
      statePill.classList.add('locked');
    } else if (st === 'dopaminebreak') {
      statePill.textContent = mode === 'gaming' ? 'GAMING ACTIVE' : 'DOPAMINE BREAK';
      statePill.classList.add('break');
    } else if (st === 'breakendingwarning') {
      statePill.textContent = 'FINAL WARNING';
      statePill.classList.add('warning');
    } else if (st === 'matchgraceperiod') {
      statePill.textContent = 'VALORANT MATCH GRACE';
      statePill.classList.add('warning');
    } else {
      statePill.textContent = 'STANDBY';
    }

    // Primary timer
    const timerSecs = st === 'matchgraceperiod'
      ? parseTimeSpanSeconds(s.valorantGraceRemaining)
      : parseTimeSpanSeconds(s.remainingInCurrentBlock);
    $('dashPrimaryTimer').textContent = formatHhMmSs(timerSecs);

    if (isIdle) {
      $('dashSubtitle').textContent = 'Permanent 24/7 Nuclear Blocklist remains strictly enforced at the OS level.';
      $('btnQuickBuild').classList.remove('hidden');
    } else {
      const idx = (s.currentBlockIndex ?? 0) + 1;
      const totalBlocks = (s.activePlanBlocks || []).length;
      const totalRem = formatHhMmSs(parseTimeSpanSeconds(s.totalRemainingInSession));
      $('dashSubtitle').textContent = `Block ${idx} of ${totalBlocks}  •  Total Session Remaining: ${totalRem}`;
      $('btnQuickBuild').classList.add('hidden');
    }

    // Crypto lock pill
    const lockPill = $('dashLockPill');
    if (s.isLockoutActive) {
      const rotSecs = parseTimeSpanSeconds(s.nextLockoutRotationIn);
      const rm = Math.floor(rotSecs / 60);
      const rs = rotSecs % 60;
      $('dashLockText').textContent = `AES-256 / SHA-256 Lock Active (#${s.lockoutRotationIndex} • next ${String(rm).padStart(2, '0')}:${String(rs).padStart(2, '0')})`;
      lockPill.classList.add('active');
    } else {
      $('dashLockText').textContent = 'Unlocked (IDLE) — Ready to configure';
      lockPill.classList.remove('active');
    }

    // Permanent shield & Valorant
    $('dashPermCount').textContent = `${(s.permanentBlockedDomainCount || 0).toLocaleString()} domains`;
    const torTag = s.isTorShieldActive !== false ? ' • Tor Shield Active • VPNs Untouched' : '';
    $('dashSinkholeText').textContent = s.isLocalDnsSinkholeActive
      ? `Active 24/7 via Dual-Stack Local DNS Sinkhole (127.0.0.1 & [::1]:53) + VPN-Proof Browser Guard${torTag}.`
      : `Active 24/7 via Managed Hosts + VPN-Proof Browser Guard${torTag}.`;

    const valSt = String(s.valorantState || 'notrunning').toLowerCase();
    $('dashValorantState').textContent =
      valSt === 'inmatch' ? 'In Active Match' :
      valSt === 'lobbyormenu' ? 'In Lobby / Menu' : 'Passive Standby';

    renderDashboardTimeline(s, mode);

    // Lock states across pages
    $('btnOpenWizard').disabled = !isIdle;
    $('builderLockedBanner').classList.toggle('hidden', isIdle);
    $('builderFormArea').classList.toggle('disabled-section', !isIdle);
    $('categoriesLockedBanner').classList.toggle('hidden', isIdle);
    $('settingsLockedBanner').classList.toggle('hidden', isIdle);
    $('wakeupLockedBanner').classList.toggle('hidden', isIdle);
    $('wakeupSettingsArea').classList.toggle('disabled-section', !isIdle);
    $('btnPreviewWakeUpGate').disabled = !isIdle;
    $('maintenanceCard').classList.toggle('disabled-section', !isIdle);
    $('updaterCard').classList.toggle('disabled-section', !isIdle);

    // Sync Wake-Up & Idle page controls & live telemetry
    const wgs = s.wakeUpGateSettings || {
      inactivityThresholdMinutes: typeof s.wakeUpDormancyMinutes === 'number' ? s.wakeUpDormancyMinutes : 60,
      triggerOnStartup: true,
      triggerOnSleepResume: true,
      triggerOnInactivity: true,
      pauseIdleDuringMediaPlayback: true
    };
    const mins = wgs.inactivityThresholdMinutes || 60;
    $('wuActiveThreshold').textContent = formatMinsHuman(mins);
    document.querySelectorAll('#wuPresetChips .chip').forEach((ch) => {
      ch.classList.toggle('active', parseInt(ch.dataset.mins, 10) === mins);
    });
    if (document.activeElement !== $('wuCustomMinsInput')) {
      $('wuCustomMinsInput').value = mins;
    }
    if (document.activeElement !== $('wuCustomSlider')) {
      $('wuCustomSlider').value = Math.max(15, Math.min(720, mins));
    }
    $('chkTriggerStartup').checked = !!wgs.triggerOnStartup;
    $('chkTriggerSleep').checked = !!wgs.triggerOnSleepResume;
    $('chkTriggerInactivity').checked = !!wgs.triggerOnInactivity;
    $('chkPauseMedia').checked = !!wgs.pauseIdleDuringMediaPlayback;

    const tel = state.idleTelemetry;
    if (tel) {
      const idSec = tel.idleSeconds || 0;
      const im = Math.floor(idSec / 60);
      const is = idSec % 60;
      $('wuLiveIdleTime').textContent = `${String(im).padStart(2, '0')}:${String(is).padStart(2, '0')}`;
      $('wuMediaStatus').textContent = tel.isMediaPlaying
        ? 'Audio/Video Playing — Idle Timer Paused'
        : (wgs.pauseIdleDuringMediaPlayback ? 'No active audio — idle timer counting' : 'Media guard disabled');
    }
    const skipQuota = s.dailySkipQuota;
    const skipStatusEl = $('wuSkipQuotaStatus');
    if (skipStatusEl) {
      if (!skipQuota || skipQuota.canSkipToday) {
        const maxSkips = skipQuota?.maxSkipsPerDay || 1;
        const used = skipQuota?.skipsUsedToday || 0;
        const rem = Math.max(0, maxSkips - used);
        skipStatusEl.textContent = `${rem}/${maxSkips} remaining today (max ${skipQuota?.maxSkipMinutes || 60}m)`;
        skipStatusEl.style.color = '#6EE7B7';
      } else {
        skipStatusEl.textContent = skipQuota.requiresCompletedFocusSession
          ? '0/1 used today — complete Study/Work + next day to reset'
          : '0/1 used today';
        skipStatusEl.style.color = '#FCD34D';
      }
    }
    if (!$('wakeUpGateModal').classList.contains('hidden')) {
      syncWebWakeUpGateSkipUi(skipQuota);
    }
    const armedBadge = $('wuArmedBadge');
    if (!isIdle) {
      armedBadge.textContent = 'PAUSED (SESSION ACTIVE)';
      armedBadge.className = 'badge-amber';
    } else if (wgs.triggerOnStartup || wgs.triggerOnSleepResume || wgs.triggerOnInactivity) {
      armedBadge.textContent = 'ARMED (IDLE)';
      armedBadge.className = 'badge-emerald';
    } else {
      armedBadge.textContent = 'ALL TRIGGERS OFF';
      armedBadge.className = 'badge-rose';
    }

    if (s.currentAppVersion) {
      $('appVersionBadge').textContent = `v${s.currentAppVersion}`;
      if (!state.updateCheckExecuted) {
        $('updateStatusText').textContent = `Enkrateia v${s.currentAppVersion} installed. Click "Check for Updates" in IDLE to check GitHub Releases.`;
      }
    }

    // Maintenance readout
    if (s.maintenance) {
      const m = s.maintenance;
      document.querySelectorAll('#maintRadioGroup .radio-card').forEach((card) => {
        const d = parseInt(card.dataset.days, 10);
        const selected = d === m.intervalDays;
        card.classList.toggle('selected', selected);
        card.querySelector('input').checked = selected;
      });
      $('maintLastRun').textContent = m.lastMaintenanceUtc ? new Date(m.lastMaintenanceUtc).toLocaleString() : 'Never';
      $('maintNextRun').textContent = m.intervalDays <= 0
        ? 'Manual Only'
        : m.nextScheduledMaintenanceUtc ? new Date(m.nextScheduledMaintenanceUtc).toLocaleString() : 'Pending first IDLE check';
      $('maintSummary').textContent = m.lastMaintenanceSummary || 'No maintenance run recorded yet.';
    }
  }

  function renderDashboardTimeline(s, mode) {
    const bar = $('dashTimelineBar');
    const blocks = s.activePlanBlocks || [];
    if (blocks.length === 0) {
      $('dashTimelineMeta').textContent = 'No active schedule';
      bar.innerHTML = '<div class="timeline-empty">Start a Study, Work, or Timed Gaming session to view live block progression</div>';
      return;
    }

    const totalMins = Math.round(parseTimeSpanSeconds(s.totalSessionDuration) / 60);
    $('dashTimelineMeta').textContent = `Total Planned: ${formatMinsHuman(totalMins)} (${blocks.length} blocks)`;

    bar.innerHTML = blocks.map((b, i) => {
      const mins = Math.max(1, Math.round(parseTimeSpanSeconds(b.duration) / 60));
      const isBreak = String(b.kind).toLowerCase() === 'dopaminebreak';
      const cls = mode === 'gaming' ? 'gaming' : isBreak ? 'break' : (mode === 'work' ? 'work' : 'study');
      const label = mode === 'gaming' ? `Gaming ${mins}m` : isBreak ? `Break ${mins}m` : (mode === 'work' ? `Work ${mins}m` : `Study ${mins}m`);
      const cur = s.currentBlockIndex === i ? 'current' : '';
      const done = s.currentBlockIndex != null && i < s.currentBlockIndex ? 'done' : '';
      return `<div class="tl-seg ${cls} ${cur} ${done}" style="flex:${mins}">${label}</div>`;
    }).join('');
  }

  // ==================== 3-MODE SESSION BUILDER ====================
  function regenerateBuilderBlocks() {
    state.selectedBlockIdx = -1;
    $('blockPopover').classList.add('hidden');

    if (state.builderMode === 'gaming') {
      state.blocks = [{ kind: 'break', minutes: state.totalFocusMinutes }];
    } else {
      const segs = state.breakCount + 1;
      const base = Math.max(1, Math.floor(state.totalFocusMinutes / segs));
      const rem = state.totalFocusMinutes % segs;
      const list = [];
      for (let i = 0; i < segs; i++) {
        list.push({ kind: 'study', minutes: base + (i < rem ? 1 : 0) });
        if (i < state.breakCount) {
          list.push({ kind: 'break', minutes: state.breakDuration });
        }
      }
      state.blocks = list;
    }
    renderBuilderTimeline();
  }

  function renderBuilderTimeline() {
    const container = $('builderTimelinePills');
    const isGaming = state.builderMode === 'gaming';
    const focusWord = state.builderMode === 'work' ? 'Work' : 'Study';

    container.innerHTML = state.blocks.map((b, i) => {
      const cls = isGaming ? 'gaming' : b.kind === 'break' ? 'break' : (state.builderMode === 'work' ? 'work' : 'study');
      const lbl = isGaming ? `Gaming ${b.minutes}m` : b.kind === 'break' ? `Break ${b.minutes}m` : `${focusWord} ${b.minutes}m`;
      const sel = i === state.selectedBlockIdx ? 'selected' : '';
      return `<button class="it-pill ${cls} ${sel}" style="flex:${Math.max(10, b.minutes)}" data-idx="${i}">${lbl}</button>`;
    }).join('');

    container.querySelectorAll('.it-pill').forEach((btn) => {
      btn.addEventListener('click', () => openBlockPopover(parseInt(btn.dataset.idx, 10)));
    });

    const focusTotal = state.blocks.filter((b) => b.kind === 'study').reduce((a, b) => a + b.minutes, 0);
    const breakTotal = state.blocks.filter((b) => b.kind === 'break').reduce((a, b) => a + b.minutes, 0);
    const breakCnt = state.blocks.filter((b) => b.kind === 'break').length;
    const grand = focusTotal + breakTotal;

    if (isGaming) {
      $('builderSummaryHeadline').textContent = `Timed Gaming Budget: ${formatMinsHuman(grand)} • 5m HUD Warning → Hard Cut (Valorant Grace Protected)`;
    } else {
      $('builderSummaryHeadline').textContent = `Total: ${formatMinsHuman(grand)}  •  ${focusWord}: ${formatMinsHuman(focusTotal)}  •  ${breakCnt} Break(s) (${breakTotal}m)`;
    }
  }

  function openBlockPopover(idx) {
    if (idx < 0 || idx >= state.blocks.length) return;
    state.selectedBlockIdx = idx;
    const b = state.blocks[idx];
    const focusWord = state.builderMode === 'work' ? 'WORK' : 'STUDY';
    const label = state.builderMode === 'gaming' ? 'TIMED GAMING' : b.kind === 'break' ? 'DOPAMINE BREAK' : `${focusWord} BLOCK`;
    $('popoverBadge').textContent = `${label} #${idx + 1}`;
    $('popMinutesInput').value = b.minutes;
    $('popMoveLeft').disabled = idx === 0;
    $('popMoveRight').disabled = idx === state.blocks.length - 1;
    $('popRemove').disabled = state.blocks.length <= 1;
    $('blockPopover').classList.remove('hidden');
    renderBuilderTimeline();
  }

  function adjustSelectedBlock(delta) {
    const idx = state.selectedBlockIdx;
    if (idx < 0 || idx >= state.blocks.length) return;
    state.blocks[idx].minutes = Math.max(1, Math.min(480, state.blocks[idx].minutes + delta));
    $('popMinutesInput').value = state.blocks[idx].minutes;
    renderBuilderTimeline();
  }

  // Mode cards
  function selectBuilderMode(mode) {
    state.builderMode = mode;
    document.querySelectorAll('.mode-card').forEach((c) => c.classList.toggle('active', c.dataset.mode === mode));
    const isGaming = state.builderMode === 'gaming';
    $('breaksControlsRow').style.display = isGaming ? 'none' : 'grid';
    $('builderAddButtons').style.display = isGaming ? 'none' : 'flex';
    $('sliderDurationLabel').textContent = isGaming ? 'Timed Gaming Budget' : (state.builderMode === 'work' ? 'Total Work Duration' : 'Total Study Duration');
    if (isGaming && state.totalFocusMinutes > 180) {
      state.totalFocusMinutes = 60;
      syncSliderAndChips();
    }
    regenerateBuilderBlocks();
  }

  document.querySelectorAll('.mode-card').forEach((card) => {
    card.addEventListener('click', () => selectBuilderMode(card.dataset.mode));
  });

  function syncSliderAndChips() {
    $('durationSlider').value = state.totalFocusMinutes;
    $('sliderDurationValue').textContent = formatMinsHuman(state.totalFocusMinutes);
    document.querySelectorAll('#durationChips .chip').forEach((ch) => {
      ch.classList.toggle('active', parseInt(ch.dataset.mins, 10) === state.totalFocusMinutes);
    });
  }

  $('durationSlider').addEventListener('input', (e) => {
    state.totalFocusMinutes = parseInt(e.target.value, 10);
    syncSliderAndChips();
    regenerateBuilderBlocks();
  });

  document.querySelectorAll('#durationChips .chip').forEach((ch) => {
    ch.addEventListener('click', () => {
      state.totalFocusMinutes = parseInt(ch.dataset.mins, 10);
      syncSliderAndChips();
      regenerateBuilderBlocks();
    });
  });

  document.querySelectorAll('#breakCountPills .pill-opt').forEach((btn) => {
    btn.addEventListener('click', () => {
      state.breakCount = parseInt(btn.dataset.val, 10);
      document.querySelectorAll('#breakCountPills .pill-opt').forEach((b) => b.classList.toggle('active', b === btn));
      regenerateBuilderBlocks();
    });
  });

  document.querySelectorAll('#breakDurPills .pill-opt').forEach((btn) => {
    btn.addEventListener('click', () => {
      state.breakDuration = parseInt(btn.dataset.val, 10);
      document.querySelectorAll('#breakDurPills .pill-opt').forEach((b) => b.classList.toggle('active', b === btn));
      regenerateBuilderBlocks();
    });
  });

  $('btnAddFocusBlock').onclick = () => {
    state.blocks.push({ kind: 'study', minutes: 45 });
    openBlockPopover(state.blocks.length - 1);
  };
  $('btnAddBreakBlock').onclick = () => {
    state.blocks.push({ kind: 'break', minutes: 15 });
    openBlockPopover(state.blocks.length - 1);
  };

  $('popMinus15').onclick = () => adjustSelectedBlock(-15);
  $('popMinus5').onclick = () => adjustSelectedBlock(-5);
  $('popPlus5').onclick = () => adjustSelectedBlock(5);
  $('popPlus15').onclick = () => adjustSelectedBlock(15);
  $('popMinutesInput').addEventListener('change', (e) => {
    const idx = state.selectedBlockIdx;
    if (idx < 0) return;
    const val = Math.max(1, Math.min(480, parseInt(e.target.value, 10) || 30));
    state.blocks[idx].minutes = val;
    e.target.value = val;
    renderBuilderTimeline();
  });
  $('popMoveLeft').onclick = () => {
    const i = state.selectedBlockIdx;
    if (i <= 0) return;
    [state.blocks[i - 1], state.blocks[i]] = [state.blocks[i], state.blocks[i - 1]];
    openBlockPopover(i - 1);
  };
  $('popMoveRight').onclick = () => {
    const i = state.selectedBlockIdx;
    if (i < 0 || i >= state.blocks.length - 1) return;
    [state.blocks[i + 1], state.blocks[i]] = [state.blocks[i], state.blocks[i + 1]];
    openBlockPopover(i + 1);
  };
  $('popRemove').onclick = () => {
    const i = state.selectedBlockIdx;
    if (state.blocks.length <= 1 || i < 0) return;
    state.blocks.splice(i, 1);
    state.selectedBlockIdx = -1;
    $('blockPopover').classList.add('hidden');
    renderBuilderTimeline();
  };
  $('popClose').onclick = () => {
    state.selectedBlockIdx = -1;
    $('blockPopover').classList.add('hidden');
    renderBuilderTimeline();
  };

  $('btnStartSession').onclick = async () => {
    const graceMin = Math.max(5, Math.min(120, parseInt($('valorantGraceInput').value, 10) || 45));
    const totalMins = state.blocks.reduce((a, b) => a + b.minutes, 0);
    const modeLabel = state.builderMode === 'work' ? 'Work Mode' : state.builderMode === 'gaming' ? 'Timed Gaming Mode' : 'Study Mode';

    const ok = await showConfirmModal(
      `Lock In — ${modeLabel}`,
      `Start this ${formatMinsHuman(totalMins)} ${modeLabel} schedule (${state.blocks.length} block(s))?\n\n` +
      `• AES-256-GCM / SHA-256 rotating lock engages immediately (rotates every 10m).\n` +
      `• Changing the Windows clock or rebooting your PC will NOT bypass the timer.\n` +
      `• Settings and blocklists unlock automatically at 00:00:00.`,
      'Lock In & Start'
    );
    if (!ok) return;

    try {
      $('btnStartSession').disabled = true;
      await bridge.call('ipc.startSession', {
        mode: state.builderMode,
        valorantGraceMinutes: graceMin,
        blocks: state.blocks.map((b) => ({ kind: b.kind === 'break' ? 'dopamineBreak' : 'study', minutes: b.minutes }))
      });
      showToast(`${modeLabel} locked in!`);
      switchView('dashboard');
    } catch (err) {
      showToast(err.message);
    } finally {
      $('btnStartSession').disabled = false;
    }
  };

  // ==================== USAGE & ACTIVITY ====================
  document.querySelectorAll('#usagePeriodTabs .seg-btn').forEach((btn) => {
    btn.addEventListener('click', () => {
      state.usagePeriodDays = parseInt(btn.dataset.days, 10);
      document.querySelectorAll('#usagePeriodTabs .seg-btn').forEach((b) => b.classList.toggle('active', b === btn));
      loadUsageAnalytics();
    });
  });
  $('btnRefreshUsage').onclick = () => loadUsageAnalytics();

  async function loadUsageAnalytics() {
    try {
      const res = await bridge.call('ipc.getUsageAnalytics', { periodDays: state.usagePeriodDays });
      if (res && res.analytics) renderUsageAnalytics(res.analytics);
    } catch (err) {
      showToast(err.message);
    }
  }

  function renderUsageAnalytics(a) {
    $('kpiTotal').textContent = formatHm(a.totalActiveSeconds);
    $('kpiStudy').textContent = formatHm(a.studySeconds);
    $('kpiWork').textContent = formatHm(a.workSeconds || 0);
    $('kpiGames').textContent = formatHm(a.gameSeconds);
    $('kpiSocial').textContent = formatHm(a.socialSeconds);
    $('kpiSessions').textContent = String(a.completedStudySessions || 0);
    $('kpiBlocked').textContent = String(a.blockedDistractionAttempts || 0);

    // Stacked bar chart
    const trend = a.dailyTrend || [];
    const maxSecs = Math.max(60, ...trend.map((d) => (d.studySeconds + (d.workSeconds || 0) + d.gameSeconds + d.socialSeconds + d.otherSeconds)));
    const maxPx = 122;

    $('usageBarChart').innerHTML = trend.map((d, i) => {
      const hStudy = Math.round((d.studySeconds / maxSecs) * maxPx);
      const hWork = Math.round(((d.workSeconds || 0) / maxSecs) * maxPx);
      const hGame = Math.round((d.gameSeconds / maxSecs) * maxPx);
      const hSocial = Math.round((d.socialSeconds / maxSecs) * maxPx);
      const hOther = Math.round((d.otherSeconds / maxSecs) * maxPx);
      const tip = `${d.localDate} — Study: ${formatHm(d.studySeconds)} | Work: ${formatHm(d.workSeconds || 0)} | Games: ${formatHm(d.gameSeconds)} | Social: ${formatHm(d.socialSeconds)}`;
      const shortDate = d.localDate.length >= 10 ? d.localDate.slice(5) : d.localDate;
      const showLbl = trend.length <= 10 || i % 5 === 0 || i === trend.length - 1;
      return `
        <div class="bar-col" title="${escHtml(tip)}">
          <div class="bar-stack">
            ${hStudy > 0 ? `<div class="bar-slice" style="height:${hStudy}px;background:#6366F1"></div>` : ''}
            ${hWork > 0 ? `<div class="bar-slice" style="height:${hWork}px;background:#0EA5E9"></div>` : ''}
            ${hGame > 0 ? `<div class="bar-slice" style="height:${hGame}px;background:#F59E0B"></div>` : ''}
            ${hSocial > 0 ? `<div class="bar-slice" style="height:${hSocial}px;background:#F43F5E"></div>` : ''}
            ${hOther > 0 ? `<div class="bar-slice" style="height:${hOther}px;background:#52525B"></div>` : ''}
          </div>
          <div class="bar-date">${showLbl ? shortDate : ''}</div>
        </div>`;
    }).join('');

    // Top apps
    const apps = a.topApps || [];
    if (apps.length === 0) {
      $('usageTopApps').innerHTML = '<div class="card-sub">No active application usage recorded for this period yet.</div>';
      return;
    }

    const catColor = { Study: '#6366F1', Work: '#0EA5E9', Games: '#F59E0B', Social: '#F43F5E', Other: '#52525B' };
    $('usageTopApps').innerHTML = apps.map((app) => {
      const color = catColor[app.categoryLabel] || '#52525B';
      return `
        <div class="top-app-row">
          <div class="top-app-name" title="${escHtml(app.executableName)}">${escHtml(app.displayName)} <span style="color:var(--text-muted)">(${escHtml(app.executableName)})</span></div>
          <span class="cat-pill cat-${escHtml(app.categoryLabel)}">${escHtml(app.categoryLabel)}</span>
          <div class="pct-track"><div class="pct-fill" style="width:${Math.min(100, app.percentageOfActive)}%;background:${color}"></div></div>
          <div class="top-app-dur mono">${formatHm(app.totalSeconds)} (${app.percentageOfActive.toFixed(0)}%)</div>
        </div>`;
    }).join('');
  }

  // ==================== CATEGORIES & 24/7 LISTS ====================
  document.querySelectorAll('#categoryTabs .pill-tab').forEach((btn) => {
    btn.addEventListener('click', () => {
      state.activeCategoryTab = btn.dataset.tab;
      document.querySelectorAll('#categoryTabs .pill-tab').forEach((b) => b.classList.toggle('active', b === btn));
      renderCategoryTab();
    });
  });

  async function loadCategoriesData() {
    try {
      const [rulesRes, pendRes] = await Promise.all([
        bridge.call('ipc.getRules'),
        bridge.call('ipc.getPendingNewApps')
      ]);
      state.appRules = rulesRes.appRules || [];
      state.domainRules = rulesRes.domainRules || [];
      state.pendingNewApps = pendRes.pendingNewApps || [];
      renderCategoryTab();
    } catch (err) {
      showToast(err.message);
    }
  }

  function isIdleNow() {
    return !state.status || (String(state.status.state).toLowerCase() === 'idle' && !state.status.isLockoutActive);
  }

  function renderCategoryTab() {
    const box = $('categoryTabContent');
    const idle = isIdleNow();
    const tab = state.activeCategoryTab;

    if (tab === 'study' || tab === 'work' || tab === 'games') {
      const tierKey = tab === 'study' ? 'studywhitelist' : tab === 'work' ? 'workwhitelist' : 'game';
      const title = tab === 'study' ? 'Study Whitelist Apps' : tab === 'work' ? 'Work & Project Apps' : 'Blocked Games & Launchers';
      const sub = tab === 'study'
        ? 'Allowed during Study & Work modes. Tracked as Study Time.'
        : tab === 'work'
        ? 'Allowed during Work mode. Tracked separately as Work Time in Usage & Activity.'
        : 'Hard-blocked during Study & Work modes; unlocked during Dopamine Breaks & Timed Gaming.';
      const items = state.appRules.filter((r) => String(r.tier).toLowerCase() === tierKey);

      box.innerHTML = `
        <div class="list-toolbar">
          <div><div class="card-title">${title} (${items.length})</div><div class="card-sub">${sub}</div></div>
          <div class="rule-actions">
            ${tab === 'games' ? `<button class="btn btn-ghost btn-sm" id="btnScanGames" ${!idle ? 'disabled' : ''}>Auto-Scan Steam / Epic / Riot</button>` : ''}
            <button class="btn btn-primary btn-sm" id="btnAddExe" ${!idle ? 'disabled' : ''}>+ Add .exe</button>
          </div>
        </div>
        <div class="rule-list">
          ${items.length === 0 ? '<div class="card-sub" style="padding:12px 0">No apps added in this tier yet.</div>' : items.map((r) => `
            <div class="rule-row">
              <div>
                <div class="rule-main">${escHtml(r.displayName)} ${r.isValorant ? '<span class="badge-emerald">Vanguard-Safe Grace</span>' : ''}</div>
                <div class="rule-sub mono">${escHtml(r.executableName)} • ${escHtml(r.source)}</div>
              </div>
              <button class="btn btn-danger-ghost btn-xs btn-del-app" data-id="${r.id}" ${!idle ? 'disabled' : ''}>Remove</button>
            </div>`).join('')}
        </div>`;

      const addBtn = $('btnAddExe');
      if (addBtn) addBtn.onclick = async () => {
        try {
          const picked = await bridge.call('dialog.pickExe');
          if (picked.cancelled) return;
          const res = await bridge.call('ipc.addAppRule', {
            tier: tab,
            displayName: picked.displayName,
            executableName: picked.executableName,
            executablePath: picked.executablePath
          });
          state.appRules = res.appRules || [];
          renderCategoryTab();
          showToast(`Added ${picked.executableName}`);
        } catch (e) { showToast(e.message); }
      };

      const scanBtn = $('btnScanGames');
      if (scanBtn) scanBtn.onclick = async () => {
        try {
          scanBtn.disabled = true;
          const res = await bridge.call('ipc.scanGames');
          state.appRules = res.appRules || [];
          renderCategoryTab();
          showToast(`Detected ${res.detectedCount} installed game(s).`);
        } catch (e) { showToast(e.message); }
      };

      box.querySelectorAll('.btn-del-app').forEach((b) => {
        b.onclick = async () => {
          try {
            const res = await bridge.call('ipc.deleteAppRule', { id: parseInt(b.dataset.id, 10) });
            state.appRules = res.appRules || [];
            renderCategoryTab();
          } catch (e) { showToast(e.message); }
        };
      });
    } else if (tab === 'social') {
      const apps = state.appRules.filter((r) => String(r.tier).toLowerCase() === 'socialentertainment');
      const doms = state.domainRules;

      box.innerHTML = `
        <div class="list-toolbar">
          <div><div class="card-title">Social &amp; Entertainment (${apps.length} apps, ${doms.length} domains)</div><div class="card-sub">Blocked during Study &amp; Work locked blocks; unlocked during Dopamine Breaks.</div></div>
          <button class="btn btn-primary btn-sm" id="btnAddSocialExe" ${!idle ? 'disabled' : ''}>+ Add Desktop App</button>
        </div>
        <div class="input-action-row" style="margin-bottom:14px">
          <input type="text" id="newDomainInput" class="input-text" placeholder="Add website domain (e.g. youtube.com, reddit.com, x.com)" ${!idle ? 'disabled' : ''} />
          <button class="btn btn-ghost btn-sm" id="btnAddDomain" ${!idle ? 'disabled' : ''}>Add Domain</button>
        </div>
        <div class="rule-list">
          ${apps.map((r) => `
            <div class="rule-row">
              <div><div class="rule-main">${escHtml(r.displayName)} <span class="badge-rose">APP</span></div><div class="rule-sub mono">${escHtml(r.executableName)}</div></div>
              <button class="btn btn-danger-ghost btn-xs btn-del-app" data-id="${r.id}" ${!idle ? 'disabled' : ''}>Remove</button>
            </div>`).join('')}
          ${doms.map((d) => `
            <div class="rule-row">
              <div><div class="rule-main mono">${escHtml(d.domain)}</div><div class="rule-sub">Session Social Blocklist (DNS + Browser Guard)</div></div>
              <button class="btn btn-danger-ghost btn-xs btn-del-dom" data-id="${d.id}" ${!idle ? 'disabled' : ''}>Remove</button>
            </div>`).join('')}
        </div>`;

      $('btnAddSocialExe').onclick = async () => {
        try {
          const picked = await bridge.call('dialog.pickExe');
          if (picked.cancelled) return;
          const res = await bridge.call('ipc.addAppRule', { tier: 'social', displayName: picked.displayName, executableName: picked.executableName, executablePath: picked.executablePath });
          state.appRules = res.appRules || [];
          renderCategoryTab();
        } catch (e) { showToast(e.message); }
      };

      $('btnAddDomain').onclick = async () => {
        const val = $('newDomainInput').value.trim();
        if (!val) return;
        try {
          const res = await bridge.call('ipc.addDomainRule', { domain: val });
          state.domainRules = res.domainRules || [];
          renderCategoryTab();
          showToast(`Added ${val}`);
        } catch (e) { showToast(e.message); }
      };

      box.querySelectorAll('.btn-del-app').forEach((b) => {
        b.onclick = async () => {
          const res = await bridge.call('ipc.deleteAppRule', { id: parseInt(b.dataset.id, 10) });
          state.appRules = res.appRules || [];
          renderCategoryTab();
        };
      });
      box.querySelectorAll('.btn-del-dom').forEach((b) => {
        b.onclick = async () => {
          const res = await bridge.call('ipc.deleteDomainRule', { id: parseInt(b.dataset.id, 10) });
          state.domainRules = res.domainRules || [];
          renderCategoryTab();
        };
      });
    } else if (tab === 'permanent') {
      const s = state.status || {};
      box.innerHTML = `
        <div class="list-toolbar">
          <div>
            <div class="card-title">${(s.permanentBlockedDomainCount || 0).toLocaleString()} Normalized Domains Active 24/7</div>
            <div class="card-sub">Enforced 24/7 even in IDLE, Dopamine Breaks, and Timed Gaming via Dual-Stack DNS Sinkhole + VPN-Proof Browser Guard.</div>
          </div>
          <div class="rule-actions">
            <button class="btn btn-ghost btn-sm" id="btnOpenPermFolder">Open Folder</button>
            <button class="btn btn-primary btn-sm" id="btnReloadPerm" ${!idle ? 'disabled' : ''}>Reload Lists</button>
          </div>
        </div>
        <div class="diag-summary mono" style="margin-bottom:14px">Folder: ${escHtml(s.permanentBlocklistsFolderPath || 'C:\\ProgramData\\Enkrateia\\blocklists\\permanent')}</div>

        <div class="card-title" style="font-size:13px;margin-bottom:6px">Instant URL / Domain Blocklist Checker</div>
        <div class="domain-check-strip" style="margin-top:0">
          <input type="text" id="permDomainCheckInput" class="input-text" placeholder="Paste any URL or domain (e.g. https://topcineema.co/watch/123 or example.com)" />
          <button class="btn btn-primary btn-sm" id="btnPermDomainCheck">Check Domain</button>
        </div>
        <div class="domain-check-result hidden" id="permDomainCheckResult"></div>`;

      $('btnOpenPermFolder').onclick = () => bridge.call('window.openPermanentFolder').catch(() => {});
      $('btnReloadPerm').onclick = async () => {
        try {
          $('btnReloadPerm').disabled = true;
          await bridge.call('ipc.reloadPermanent');
          showToast('Permanent 24/7 domain lists reloaded.');
          renderCategoryTab();
        } catch (e) { showToast(e.message); }
      };
      $('btnPermDomainCheck').onclick = () => runDomainCheck($('permDomainCheckInput'), $('permDomainCheckResult'));
      $('permDomainCheckInput').addEventListener('keydown', (ev) => {
        if (ev.key === 'Enter') runDomainCheck($('permDomainCheckInput'), $('permDomainCheckResult'));
      });
    } else if (tab === 'pending') {
      const items = state.pendingNewApps || [];
      box.innerHTML = `
        <div class="list-toolbar">
          <div><div class="card-title">Newly Detected Desktop Apps (${items.length})</div><div class="card-sub">Newly installed Steam/Epic/Riot games are auto-blocked immediately. Classify other newly installed apps below.</div></div>
          <button class="btn btn-ghost btn-sm" id="btnScanNew">Scan Now</button>
        </div>
        <div class="rule-list">
          ${items.length === 0 ? '<div class="card-sub" style="padding:12px 0">All caught up! No unclassified newly installed apps pending review.</div>' : items.map((a) => `
            <div class="rule-row">
              <div>
                <div class="rule-main">${escHtml(a.displayName)} <span class="mono" style="color:var(--text-muted)">(${escHtml(a.executableName)})</span></div>
                <div class="rule-sub">Source: ${escHtml(a.source)}</div>
              </div>
              <div class="rule-actions">
                <button class="btn btn-ghost btn-xs btn-cls" data-id="${a.id}" data-tier="study" ${!idle ? 'disabled' : ''}>Study</button>
                <button class="btn btn-ghost btn-xs btn-cls" data-id="${a.id}" data-tier="work" ${!idle ? 'disabled' : ''}>Work</button>
                <button class="btn btn-ghost btn-xs btn-cls" data-id="${a.id}" data-tier="social" ${!idle ? 'disabled' : ''}>Social</button>
                <button class="btn btn-ghost btn-xs btn-cls" data-id="${a.id}" data-tier="game" ${!idle ? 'disabled' : ''}>Games</button>
                <button class="btn btn-danger-ghost btn-xs btn-cls" data-id="${a.id}" data-ignore="1" ${!idle ? 'disabled' : ''}>Ignore</button>
              </div>
            </div>`).join('')}
        </div>`;

      $('btnScanNew').onclick = async () => {
        try {
          const res = await bridge.call('ipc.scanNewInstalls');
          state.pendingNewApps = res.pendingNewApps || [];
          state.appRules = res.appRules || [];
          renderCategoryTab();
          showToast('New-install scan complete.');
        } catch (e) { showToast(e.message); }
      };

      box.querySelectorAll('.btn-cls').forEach((b) => {
        b.onclick = async () => {
          try {
            const res = await bridge.call('ipc.classifyPendingApp', {
              knownAppId: parseInt(b.dataset.id, 10),
              targetTier: b.dataset.tier || null,
              ignore: b.dataset.ignore === '1'
            });
            state.pendingNewApps = res.pendingNewApps || [];
            state.appRules = res.appRules || [];
            renderCategoryTab();
          } catch (e) { showToast(e.message); }
        };
      });
    }
  }

  // ==================== SETTINGS, SELF-HEAL & UPDATER ====================
  document.querySelectorAll('#maintRadioGroup .radio-card').forEach((card) => {
    card.addEventListener('click', async () => {
      const days = parseInt(card.dataset.days, 10);
      try {
        await bridge.call('ipc.setMaintenanceInterval', { intervalDays: days });
        showToast(days === 0 ? 'Automatic cleanup set to Manual Only.' : `Cleanup schedule set to every ${days} day(s).`);
      } catch (e) { showToast(e.message); }
    });
  });

  $('btnRunCleanup').onclick = async () => {
    try {
      $('btnRunCleanup').disabled = true;
      const res = await bridge.call('ipc.runMaintenanceNow');
      showToast(res.report?.summary || 'Self-cleanup complete.');
    } catch (e) { showToast(e.message); }
    finally { $('btnRunCleanup').disabled = false; }
  };

  $('btnRunSelfHeal').onclick = async () => {
    try {
      $('btnRunSelfHeal').disabled = true;
      $('diagSummaryText').textContent = 'Running Self-Heal & Diagnostics (IPv4 + IPv6 DNS, upstream failover, adapter bindings, SQLite WAL, hosts/IFEO)...';
      const res = await bridge.call('ipc.runSelfHealDiagnostics');
      const r = res.report;
      if (!r) return;
      $('diagSummaryText').textContent = `[${new Date(r.ranUtc).toLocaleTimeString()}] ${r.summary}`;
      $('diagSummaryText').style.color = r.overallHealthy ? '#6EE7B7' : '#FCD34D';

      $('diagChecksList').innerHTML = (r.checks || []).map((c) => {
        const badge = c.passed
          ? (c.repaired ? '<span class="badge-amber">REPAIRED</span>' : '<span class="badge-emerald">PASS</span>')
          : '<span class="badge-rose">WARN</span>';
        return `
          <div class="diag-row">
            <div><div class="rule-main">${escHtml(c.name)}</div><div class="rule-sub">${escHtml(c.detail)}</div></div>
            ${badge}
          </div>`;
      }).join('');
    } catch (e) {
      $('diagSummaryText').textContent = `Diagnostics failed: ${e.message}`;
      $('diagSummaryText').style.color = '#FDA4AF';
    } finally {
      $('btnRunSelfHeal').disabled = false;
    }
  };

  // ==================== WAKE-UP & IDLE PAGE HANDLERS ====================
  async function saveWakeUpGateSettings(overrideMins) {
    const mins = typeof overrideMins === 'number'
      ? Math.max(15, Math.min(720, overrideMins))
      : Math.max(15, Math.min(720, parseInt($('wuCustomMinsInput').value, 10) || 60));

    try {
      await bridge.call('ipc.setWakeUpGateSettings', {
        inactivityThresholdMinutes: mins,
        triggerOnStartup: $('chkTriggerStartup').checked,
        triggerOnSleepResume: $('chkTriggerSleep').checked,
        triggerOnInactivity: $('chkTriggerInactivity').checked,
        pauseIdleDuringMediaPlayback: $('chkPauseMedia').checked
      });
      showToast(`Wake-Up & Idle saved (${formatMinsHuman(mins)}).`);
    } catch (e) { showToast(e.message); }
  }

  document.querySelectorAll('#wuPresetChips .chip').forEach((ch) => {
    ch.addEventListener('click', () => {
      const m = parseInt(ch.dataset.mins, 10);
      $('wuCustomMinsInput').value = m;
      $('wuCustomSlider').value = m;
      saveWakeUpGateSettings(m);
    });
  });

  $('wuCustomSlider').addEventListener('input', (e) => {
    $('wuCustomMinsInput').value = e.target.value;
  });
  $('wuCustomSlider').addEventListener('change', (e) => {
    saveWakeUpGateSettings(parseInt(e.target.value, 10));
  });
  $('btnApplyCustomThreshold').onclick = () => saveWakeUpGateSettings();
  $('chkTriggerStartup').onchange = () => saveWakeUpGateSettings();
  $('chkTriggerSleep').onchange = () => saveWakeUpGateSettings();
  $('chkTriggerInactivity').onchange = () => saveWakeUpGateSettings();
  $('chkPauseMedia').onchange = () => saveWakeUpGateSettings();

  $('btnPreviewWakeUpGate').onclick = () => bridge.call('window.previewWakeUpGate').catch((e) => showToast(e.message));

  $('btnCheckUpdates').onclick = async () => {
    try {
      state.updateCheckExecuted = true;
      $('btnCheckUpdates').disabled = true;
      $('btnOpenRelease').classList.add('hidden');
      $('btnDownloadInstallUpdate').classList.add('hidden');
      $('updateProgressWrap').classList.add('hidden');
      state.lastDownloadAssetUrl = null;
      $('updateStatusText').textContent = 'Checking official GitHub Releases...';
      $('updateStatusText').style.color = 'var(--text-secondary)';

      const res = await bridge.call('ipc.checkForUpdates', {});
      const u = res.updateCheck;
      if (!u) return;
      $('updateStatusText').textContent = u.message;
      $('updateStatusText').style.color = u.updateAvailable ? '#FCD34D' : (u.latestVersion ? '#6EE7B7' : '#FDA4AF');
      if (u.releaseNotesUrl) {
        state.lastReleaseUrl = u.releaseNotesUrl;
        $('btnOpenRelease').classList.remove('hidden');
      }
      if (u.updateAvailable && u.downloadAssetUrl) {
        state.lastDownloadAssetUrl = u.downloadAssetUrl;
        $('btnDownloadInstallUpdate').classList.remove('hidden');
      }
    } catch (e) {
      $('updateStatusText').textContent = e.message;
      $('updateStatusText').style.color = '#FDA4AF';
    } finally {
      $('btnCheckUpdates').disabled = false;
    }
  };

  $('btnDownloadInstallUpdate').onclick = async () => {
    if (!state.lastDownloadAssetUrl) return;
    try {
      $('btnDownloadInstallUpdate').disabled = true;
      $('btnCheckUpdates').disabled = true;
      $('updateProgressWrap').classList.remove('hidden');
      $('updateProgressFill').style.width = '5%';
      $('updateProgressLabel').textContent = 'Starting download...';
      await bridge.call('updater.downloadAndInstall', { downloadUrl: state.lastDownloadAssetUrl });
      showToast('Updater launched! Enkrateia will restart automatically once binaries are updated.');
    } catch (e) {
      $('updateProgressLabel').textContent = `Update failed: ${e.message}`;
      showToast(e.message);
      $('btnDownloadInstallUpdate').disabled = false;
      $('btnCheckUpdates').disabled = false;
    }
  };

  $('btnOpenRelease').onclick = () => {
    if (state.lastReleaseUrl) bridge.call('window.openExternalUrl', { url: state.lastReleaseUrl }).catch(() => {});
  };

  // ==================== INSTANT URL / DOMAIN CHECKER ====================
  async function runDomainCheck(inputEl, resultEl) {
    const raw = (inputEl?.value || '').trim();
    if (!raw) {
      resultEl.classList.add('hidden');
      return;
    }

    try {
      const res = await bridge.call('ipc.checkDomain', { domain: raw });
      const l = res?.lookup;
      if (!l) return;

      resultEl.classList.remove('hidden', 'is-blocked', 'is-not-found', 'is-allowlisted');
      if (l.isAllowlisted) {
        resultEl.classList.add('is-allowlisted');
        resultEl.innerHTML = `<span class="chk-icon">✓</span><span><strong>Allowlisted — Not Blocked</strong> • ${escHtml(l.normalizedDomain)} (rule: <code>${escHtml(l.matchedRule)}</code>)</span>`;
      } else if (l.isBlocked) {
        resultEl.classList.add('is-blocked');
        const label = l.source === 'Session' ? 'Blocked (Active Session)' : 'Blocked (Found in 24/7 Permanent Blocklist)';
        resultEl.innerHTML = `<span class="chk-icon">✓</span><span><strong>${label}</strong> • rule: <code>${escHtml(l.matchedRule)}</code></span>`;
      } else if (!l.isValidInput) {
        resultEl.classList.add('is-not-found');
        resultEl.innerHTML = `<span class="chk-icon">✕</span><span>${escHtml(l.message)}</span>`;
      } else {
        resultEl.classList.add('is-not-found');
        resultEl.innerHTML = `<span class="chk-icon">✕</span><span><strong>Not Found</strong> — <code>${escHtml(l.normalizedDomain)}</code> is not blocked by Enkrateia.</span>`;
      }
    } catch (e) {
      resultEl.classList.remove('hidden', 'is-blocked', 'is-allowlisted');
      resultEl.classList.add('is-not-found');
      resultEl.innerHTML = `<span class="chk-icon">✕</span><span>${escHtml(e.message)}</span>`;
    }
  }

  $('btnDashDomainCheck').onclick = () => runDomainCheck($('dashDomainCheckInput'), $('dashDomainCheckResult'));
  $('dashDomainCheckInput').addEventListener('keydown', (ev) => {
    if (ev.key === 'Enter') runDomainCheck($('dashDomainCheckInput'), $('dashDomainCheckResult'));
  });

  // Shared Wake-Up Intent Gate Modal handlers (Linux Photino parity)
  function syncWebWakeUpGateSkipUi(quota) {
    const btn = $('gateBtnSkipToggle');
    const panel = $('gateSkipPanel');
    const canSkip = !quota || quota.canSkipToday !== false;
    btn.disabled = !canSkip;
    if (canSkip) {
      const maxSkips = quota?.maxSkipsPerDay || 1;
      const rem = Math.max(0, maxSkips - (quota?.skipsUsedToday || 0));
      btn.textContent = `Temporary Skip (${rem} remaining today • max ${quota?.maxSkipMinutes || 60}m)`;
    } else {
      btn.textContent = quota?.blockedReason || 'Daily skip already used — choose Study, Work, or Timed Gaming to continue.';
      panel.classList.add('hidden');
    }
  }

  async function resolveWebWakeUpGate(choice, skipMinutes) {
    $('wakeUpGateModal').classList.add('hidden');
    try {
      await bridge.call('gate.resolve', { choice, skipMinutes });
    } catch (e) { showToast(e.message); }
  }
  $('gateBtnStudy').onclick = () => resolveWebWakeUpGate('study', 0);
  $('gateBtnWork').onclick = () => resolveWebWakeUpGate('work', 0);
  $('gateBtnGaming').onclick = () => resolveWebWakeUpGate('gaming', 0);
  $('gateBtnSkipToggle').onclick = () => {
    if ($('gateBtnSkipToggle').disabled) return;
    $('gateSkipPanel').classList.toggle('hidden');
  };
  $('gateSkipSlider').addEventListener('input', (e) => {
    const mins = Math.max(15, Math.min(60, parseInt(e.target.value, 10) || 30));
    $('gateSkipVal').textContent = formatMinsHuman(mins);
  });
  $('gateBtnConfirmSkip').onclick = () => {
    const mins = Math.max(15, Math.min(60, parseInt($('gateSkipSlider').value, 10) || 30));
    resolveWebWakeUpGate('skip', mins);
  };

  // ==================== INIT ====================
  syncSliderAndChips();
  regenerateBuilderBlocks();
  bridge.call('ipc.getStatus').then(handleStatePush).catch(() => {});
})();
