// Entry module for public/host.html. Owns screen switching, the lobby,
// footer buttons and wiring between the socket and the view modules.

import { connect } from '../common/socket.js';
import {
  showQuestion,
  updateAnswers,
  showReveal,
  startTimer,
  stopTimer,
} from './question-view.js';
import { showLeaderboard, showPodium } from './leaderboard-view.js';

const SCREENS = ['connecting', 'lobby', 'question', 'leaderboard', 'end'];
const IN_GAME = ['question', 'leaderboard'];

const $ = (id) => document.getElementById(id);

function on(id, eventName, handler) {
  const el = $(id);
  if (el) el.addEventListener(eventName, handler);
}

// ---- Settings from the URL ----------------------------------------------

const params = new URLSearchParams(location.search);
let questionCount = parseInt(params.get('n'), 10);
if (!Number.isFinite(questionCount)) questionCount = 10;
questionCount = Math.min(30, Math.max(1, questionCount));

// ---- State ---------------------------------------------------------------

let currentScreen = 'connecting';
let advanceType = null; // message type sent by #btn-advance, or null when disabled
let serverOffset = 0;   // serverTime - Date.now(), captured on game:question
let toastTimer = 0;
let conn = null;

// ---- Helpers -------------------------------------------------------------

function send(msg) {
  if (conn) conn.send(msg);
}

function showScreen(name) {
  currentScreen = name;
  for (const s of SCREENS) {
    const el = $('screen-' + s);
    if (el) el.classList.toggle('active', s === name);
  }
  const footer = $('host-footer');
  if (footer) {
    const visible = name !== 'connecting' && name !== 'end';
    footer.style.display = visible ? '' : 'none';
  }
}

function setAdvance(label, type) {
  const btn = $('btn-advance');
  advanceType = type;
  if (btn) {
    btn.textContent = label;
    btn.disabled = !type;
  }
}

function toast(text) {
  const el = $('toast');
  if (!el) return;
  el.textContent = text;
  el.classList.add('show');
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => el.classList.remove('show'), 3000);
}

function setConnection(online) {
  const el = $('connection-status');
  if (!el) return;
  let dot = el.querySelector('.status-dot');
  if (!dot) {
    dot = document.createElement('span');
    dot.className = 'status-dot';
  }
  dot.classList.toggle('online', online);
  dot.classList.toggle('offline', !online);
  el.classList.toggle('online', online);
  el.classList.toggle('offline', !online);
  el.replaceChildren(dot, document.createTextNode(online ? ' Online' : ' Offline'));
}

function renderLobby(players) {
  const list = $('lobby-players');
  if (list) {
    list.replaceChildren(
      ...players.map((p) => {
        const chip = document.createElement('span');
        chip.className = 'player-chip';
        chip.textContent = String(p.name);
        return chip;
      })
    );
  }
  const n = players.length;
  const count = $('lobby-count');
  if (count) count.textContent = `${n} ${n === 1 ? 'player' : 'players'}`;
  const start = $('btn-start');
  if (start) start.disabled = n < 1;
}

// ---- Message handling ----------------------------------------------------

function handleMessage(msg) {
  switch (msg.type) {
    case 'room:created': {
      stopTimer();
      setAdvance('Reveal answer', null);
      $('room-code') && ($('room-code').textContent = String(msg.code));
      $('join-url') && ($('join-url').textContent = location.origin + String(msg.joinUrl));
      document.title = `CodeHoot - ${msg.questionCount} questions`;
      renderLobby([]);
      showScreen('lobby');
      break;
    }

    case 'room:lobby': {
      renderLobby(Array.isArray(msg.players) ? msg.players : []);
      break;
    }

    case 'room:closed': {
      stopTimer();
      const reason = String(msg.reason || 'Room closed');
      toast(reason);
      renderLobby([]);
      const count = $('lobby-count');
      if (count) count.textContent = `Room closed: ${reason}`;
      setAdvance('Reveal answer', null);
      showScreen('lobby');
      break;
    }

    case 'error': {
      toast(String(msg.message ?? 'Error'));
      break;
    }

    case 'game:question': {
      serverOffset = msg.serverTime - Date.now();
      showScreen('question');
      showQuestion(msg, msg.total);
      startTimer(msg.endsAt, serverOffset, msg.timeLimit);
      setAdvance('Reveal answer', 'host:reveal');
      break;
    }

    case 'game:answers': {
      updateAnswers({ answered: msg.answered, total: msg.total });
      break;
    }

    case 'game:reveal': {
      stopTimer();
      showReveal(msg);
      setAdvance('Show leaderboard', 'host:next');
      break;
    }

    case 'game:leaderboard': {
      showScreen('leaderboard');
      showLeaderboard(msg);
      const last = msg.index + 1 >= msg.total;
      setAdvance(last ? 'Finish' : 'Next question', 'host:next');
      break;
    }

    case 'game:end': {
      stopTimer();
      showScreen('end');
      showPodium(msg);
      setAdvance('Reveal answer', null);
      break;
    }

    default:
      // Unknown types are ignored.
      break;
  }
}

// ---- Socket --------------------------------------------------------------

conn = connect({
  onOpen() {
    try {
      setConnection(true);
      send({ type: 'host:create', questionCount });
    } catch (err) {
      console.error(err);
    }
  },
  onMessage(msg) {
    try {
      handleMessage(msg);
    } catch (err) {
      console.error(err);
    }
  },
  onClose() {
    try {
      setConnection(false);
    } catch (err) {
      console.error(err);
    }
  },
});

// ---- Buttons -------------------------------------------------------------

on('btn-start', 'click', () => {
  send({ type: 'host:start' });
});

on('btn-advance', 'click', () => {
  if (advanceType) send({ type: advanceType });
});

on('btn-end', 'click', () => {
  if (!IN_GAME.includes(currentScreen)) return;
  if (confirm('End the game now? Final results will be shown to everyone.')) {
    send({ type: 'host:end' });
  }
});

// ---- Initial state -------------------------------------------------------

showScreen('connecting');
setConnection(false);
setAdvance('Reveal answer', null);
