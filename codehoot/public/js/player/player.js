// Entry module for public/player.html. Owns all phone screens.
// Server is authoritative; this file only renders and sends inputs.

import { connect } from '../common/socket.js';

const KEY_PLAYER_ID = 'codehoot.playerId';
const KEY_NAME = 'codehoot.name';
const KEY_CODE = 'codehoot.code';
const RESULT_DELAY_MS = 3000;
const TOAST_MS = 3000;
const TIMER_TICK_MS = 200;

const $ = (id) => document.getElementById(id);

const store = {
  get(key) {
    try { return sessionStorage.getItem(key); } catch (err) { return null; }
  },
  set(key, value) {
    try { sessionStorage.setItem(key, value); } catch (err) { /* storage unavailable */ }
  },
  remove(key) {
    try { sessionStorage.removeItem(key); } catch (err) { /* storage unavailable */ }
  },
};

const state = {
  open: false,
  pendingJoin: null,      // { code, name, playerId? } waiting for room:joined or error
  playerId: null,
  code: null,
  name: null,
  score: 0,
  questionActive: false,
  answered: false,
  endsAt: 0,
  offset: 0,              // serverTime - Date.now() captured when game:question arrived
  limitMs: 0,
  timerId: null,
  resultTimerId: null,
  toastTimerId: null,
};

let conn = null;

function guard(label, fn) {
  return (...args) => {
    try {
      fn(...args);
    } catch (err) {
      console.error('[player] ' + label + ' failed:', err);
    }
  };
}

function sanitizeDigits(value) {
  return String(value).replace(/\D/g, '').slice(0, 6);
}

function setText(id, text) {
  const el = $(id);
  if (el) el.textContent = text;
}

function isActive(name) {
  const el = $('screen-' + name);
  return !!el && el.classList.contains('active');
}

function showScreen(name) {
  document.querySelectorAll('.screen').forEach((el) => {
    el.classList.toggle('active', el.id === 'screen-' + name);
  });
}

function send(msg) {
  if (conn) conn.send(msg);
}

function setStatus(online, text) {
  const el = $('p-status');
  if (!el) return;
  let dot = el.querySelector('.status-dot');
  if (!dot) {
    dot = document.createElement('span');
    dot.className = 'status-dot';
    el.prepend(dot);
  }
  dot.classList.toggle('online', online);
  dot.classList.toggle('offline', !online);
  el.dataset.state = online ? 'online' : 'offline';
  let label = el.querySelector('.status-text');
  if (!label) {
    label = document.createElement('span');
    label.className = 'status-text';
    el.appendChild(label);
  }
  label.textContent = text;
}

function toast(text) {
  let el = $('toast');
  if (!el) {
    el = document.createElement('div');
    el.id = 'toast';
    el.className = 'toast';
    document.body.appendChild(el);
  }
  el.textContent = text;
  el.classList.add('show');
  if (state.toastTimerId !== null) clearTimeout(state.toastTimerId);
  state.toastTimerId = setTimeout(() => {
    state.toastTimerId = null;
    el.classList.remove('show');
  }, TOAST_MS);
}

function vibrate(ms) {
  try {
    if (typeof navigator !== 'undefined' && typeof navigator.vibrate === 'function') {
      navigator.vibrate(ms);
    }
  } catch (err) { /* optional */ }
}

function showJoinError(text) {
  setText('join-error', text);
}

function clearJoinError() {
  setText('join-error', '');
}

function setJoinBusy(busy) {
  const btn = $('btn-join');
  if (btn) btn.disabled = busy;
}

function lobbyText(n) {
  return n === 1 ? '1 player in the lobby' : `${n} players in the lobby`;
}

function waitTextFor(phase) {
  return phase === 'lobby' ? 'Waiting for the host to start…' : 'Waiting for the next question…';
}

// Timer

function remainingMs() {
  return state.endsAt - (Date.now() + state.offset);
}

function stopTimer() {
  if (state.timerId !== null) {
    clearInterval(state.timerId);
    state.timerId = null;
  }
}

function startTimer() {
  stopTimer();
  const bar = $('p-timer-bar');
  const tick = () => {
    const left = remainingMs();
    const ratio = state.limitMs > 0 ? left / state.limitMs : 0;
    const clamped = Math.max(0, Math.min(1, ratio));
    if (bar) bar.style.width = (clamped * 100).toFixed(1) + '%';
    if (left <= 0) stopTimer();
  };
  tick();
  state.timerId = setInterval(guard('timer', tick), TIMER_TICK_MS);
}

function cancelResultTimer() {
  if (state.resultTimerId !== null) {
    clearTimeout(state.resultTimerId);
    state.resultTimerId = null;
  }
}

// Join form

function onJoinSubmit(event) {
  event.preventDefault();
  const joinCode = $('join-code');
  const joinName = $('join-name');
  const code = joinCode ? joinCode.value.trim() : '';
  const name = joinName ? joinName.value.trim() : '';

  if (!/^\d{6}$/.test(code)) {
    showJoinError('Enter the 6-digit code shown on the host screen.');
    return;
  }
  if (name.length === 0) {
    showJoinError('Enter a name.');
    return;
  }
  if (name.length > 20) {
    showJoinError('Name must be 20 characters or fewer.');
    return;
  }

  clearJoinError();
  const payload = { code, name };
  if (store.get(KEY_CODE) === code) {
    const id = store.get(KEY_PLAYER_ID);
    if (id) payload.playerId = id;
  }
  state.pendingJoin = payload;
  setJoinBusy(true);
  if (state.open) {
    send({ type: 'player:join', ...payload });
  }
  // If the socket is not open yet, onOpen sends pendingJoin.
}

// Socket handlers

function handleOpen() {
  state.open = true;
  setStatus(true, 'Online');

  if (state.pendingJoin) {
    send({ type: 'player:join', ...state.pendingJoin });
    return;
  }

  const id = store.get(KEY_PLAYER_ID);
  const code = store.get(KEY_CODE);
  const name = store.get(KEY_NAME);
  if (id && code && name) {
    send({ type: 'player:join', code, name, playerId: id });
  }
}

function handleClose() {
  state.open = false;
  setStatus(false, 'Reconnecting…');
}

function handleMessage(raw) {
  const msg = typeof raw === 'string' ? JSON.parse(raw) : raw;
  if (!msg || typeof msg.type !== 'string') return;

  switch (msg.type) {
    case 'room:joined': return onRoomJoined(msg);
    case 'room:lobby': return onRoomLobby(msg);
    case 'game:question': return onGameQuestion(msg);
    case 'game:reveal': return onGameReveal();
    case 'player:result': return onPlayerResult(msg);
    case 'game:leaderboard': return onGameLeaderboard();
    case 'game:end': return onGameEnd(msg);
    case 'room:closed': return onRoomClosed(msg);
    case 'error': return onError(msg);
    default: return; // unknown types are no-ops
  }
}

function onRoomJoined(msg) {
  state.playerId = msg.playerId;
  state.code = msg.code;
  state.name = msg.name;
  state.score = Number(msg.score) || 0;
  store.set(KEY_PLAYER_ID, String(msg.playerId));
  store.set(KEY_CODE, String(msg.code));
  store.set(KEY_NAME, String(msg.name));

  state.pendingJoin = null;
  setJoinBusy(false);
  clearJoinError();
  stopTimer();
  cancelResultTimer();
  state.questionActive = false;

  if (msg.phase === 'ended') {
    setText('end-rank', '-');
    setText('end-score', String(state.score));
    showScreen('end');
    return;
  }

  setText('wait-name', String(msg.name));
  setText('wait-msg', waitTextFor(msg.phase));
  showScreen('wait');
}

function onRoomLobby(msg) {
  const players = Array.isArray(msg.players) ? msg.players : [];
  if (isActive('wait')) setText('wait-msg', lobbyText(players.length));
}

function onGameQuestion(msg) {
  state.endsAt = Number(msg.endsAt);
  state.offset = Number(msg.serverTime) - Date.now();
  state.limitMs = Number(msg.timeLimit) * 1000;
  state.answered = false;
  state.questionActive = true;
  cancelResultTimer();

  const choices = Array.isArray(msg.choices) ? msg.choices : [];
  document.querySelectorAll('#p-choices .choice').forEach((btn) => {
    const i = Number(btn.dataset.index);
    btn.textContent = String(choices[i] ?? '');
    btn.disabled = false;
    btn.classList.remove('chosen');
  });

  showScreen('answer');
  startTimer();
}

function onChoiceClick(event) {
  const btn = event.target && event.target.closest ? event.target.closest('button.choice') : null;
  if (!btn || !state.questionActive || state.answered || btn.disabled) return;

  const choice = Number(btn.dataset.index);
  state.answered = true;
  btn.classList.add('chosen');
  document.querySelectorAll('#p-choices .choice').forEach((b) => { b.disabled = true; });
  send({ type: 'player:answer', choice });
  setText('locked-msg', 'Waiting for the others…');
  showScreen('locked');
}

function onGameReveal() {
  // Screen stays as it is; player:result follows right after.
  stopTimer();
  state.questionActive = false;
}

function onPlayerResult(msg) {
  stopTimer();
  state.questionActive = false;
  const answered = !!msg.answered;
  const correct = !!msg.correct;
  if (typeof msg.score === 'number') state.score = msg.score;

  const card = $('screen-result');
  if (card) {
    card.classList.toggle('is-correct', correct);
    card.classList.toggle('is-wrong', !correct);
  }

  setText('result-icon', correct ? '✓' : '✗');
  let title;
  if (!answered) title = "Time's up!";
  else title = correct ? 'Correct!' : 'Wrong';
  setText('result-title', title);
  setText('result-points', `+${Number(msg.points) || 0} points`);
  setText('result-score', `Score: ${state.score}`);
  setText('result-rank', typeof msg.rank === 'number' ? `Rank: #${msg.rank}` : 'Rank: -');

  if (correct) vibrate(200);

  showScreen('result');
  cancelResultTimer();
  state.resultTimerId = setTimeout(guard('result timer', () => {
    state.resultTimerId = null;
    setText('wait-msg', 'Waiting for the next question…');
    showScreen('wait');
  }), RESULT_DELAY_MS);
}

function onGameLeaderboard() {
  if (isActive('result')) {
    cancelResultTimer();
    setText('wait-msg', 'Waiting for the next question…');
    showScreen('wait');
  }
}

function onGameEnd(msg) {
  stopTimer();
  cancelResultTimer();
  state.questionActive = false;

  const ranking = Array.isArray(msg.ranking) ? msg.ranking : [];
  const mine = ranking.find((entry) => entry && entry.id === state.playerId);
  const hasRank = mine && typeof mine.rank === 'number';
  setText('end-rank', hasRank ? `#${mine.rank}` : '-');
  setText('end-score', String(mine ? mine.score : state.score));
  showScreen('end');
}

function onRoomClosed(msg) {
  stopTimer();
  cancelResultTimer();
  state.questionActive = false;
  state.pendingJoin = null;
  state.playerId = null;
  store.remove(KEY_PLAYER_ID);

  setStatus(false, 'Offline');
  toast(msg.reason ? String(msg.reason) : 'The game was closed.');
  setText('wait-msg', 'The host closed the game.');
  showScreen('wait');
}

function onError(msg) {
  const message = msg.message ? String(msg.message) : 'Something went wrong.';
  const inJoin = isActive('join');
  const forgetRoom = /not found|name.*taken/i.test(message);

  if (forgetRoom) {
    state.playerId = null;
    store.remove(KEY_PLAYER_ID);
  }

  if (inJoin || forgetRoom) {
    // Stuck rejoin on the wait screen is not recoverable, so send the player to the join form.
    state.pendingJoin = null;
    if (!inJoin) showScreen('join');
    showJoinError(message);
    setJoinBusy(false);
  } else {
    toast(message);
  }
}

// Init

function init() {
  const params = new URLSearchParams(window.location.search);
  const urlCode = sanitizeDigits(params.get('code') || '');
  const storedCode = store.get(KEY_CODE);

  if (urlCode.length === 6 && urlCode !== storedCode) {
    store.remove(KEY_PLAYER_ID);
    store.set(KEY_CODE, urlCode);
  }

  const joinCode = $('join-code');
  const joinName = $('join-name');
  if (joinCode) {
    joinCode.value = sanitizeDigits(urlCode || storedCode || '');
    joinCode.addEventListener('input', guard('code input', () => {
      joinCode.value = sanitizeDigits(joinCode.value);
    }));
  }
  if (joinName && !joinName.value) {
    const storedName = store.get(KEY_NAME);
    if (storedName) joinName.value = storedName;
  }
  if (urlCode && joinName) joinName.focus();

  const joinForm = $('join-form');
  if (joinForm) joinForm.addEventListener('submit', guard('join submit', onJoinSubmit));

  const choicesEl = $('p-choices');
  if (choicesEl) choicesEl.addEventListener('click', guard('choice', onChoiceClick));

  setStatus(false, 'Connecting…');
  conn = connect({
    onOpen: guard('open', handleOpen),
    onMessage: guard('message', handleMessage),
    onClose: guard('close', handleClose),
  });
}

try {
  init();
} catch (err) {
  console.error('[player] init failed:', err);
}
