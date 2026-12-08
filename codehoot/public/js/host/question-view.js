// Host question view: renders the question, live answer count, reveal bars and countdown.
// All server-supplied data goes through textContent, never innerHTML.

const SHAPES = ['▲', '◆', '●', '■'];

let timerId = null;

function $(id) {
  return document.getElementById(id);
}

function tileEls() {
  const container = $('q-choices');
  return container ? Array.from(container.querySelectorAll('.tile')).slice(0, 4) : [];
}

function barEls() {
  const container = $('reveal-bars');
  return container ? Array.from(container.querySelectorAll('.bar')).slice(0, 4) : [];
}

function setHidden(el, hidden) {
  if (el) el.hidden = hidden;
}

function clamp(n, lo, hi) {
  return Math.min(hi, Math.max(lo, n));
}

export function showQuestion(msg, total) {
  const progress = $('q-progress');
  if (progress) progress.textContent = `${msg.index + 1} / ${total}`;

  const text = $('q-text');
  if (text) text.textContent = msg.text ?? '';

  const code = $('q-code');
  if (code) {
    if (typeof msg.code === 'string' && msg.code.length > 0) {
      code.textContent = msg.code;
      code.hidden = false;
    } else {
      code.textContent = '';
      code.hidden = true;
    }
  }

  const choices = $('q-choices');
  if (choices) {
    choices.hidden = false;
    choices.style.display = '';
  }
  const tiles = tileEls();
  tiles.forEach((tile, i) => {
    tile.hidden = false;
    tile.style.display = '';
    tile.classList.remove('correct', 'wrong', 'dim');
    const tileText = tile.querySelector('.tile-text');
    if (tileText) tileText.textContent = msg.choices?.[i] ?? '';
    const tileShape = tile.querySelector('.tile-shape');
    if (tileShape) tileShape.textContent = SHAPES[i];
  });

  // Reset reveal state.
  setHidden($('reveal-bars'), true);
  barEls().forEach((bar) => {
    bar.classList.remove('correct', 'wrong');
    const fill = bar.querySelector('.bar-fill');
    if (fill) fill.style.height = '0%';
    const count = bar.querySelector('.bar-count');
    if (count) count.textContent = '';
  });
  const explanation = $('q-explanation');
  if (explanation) {
    explanation.textContent = '';
    explanation.hidden = true;
  }

  const answered = $('q-answered');
  if (answered) answered.textContent = `0 / ${total} answered`;

  const timerBar = $('q-timer-bar');
  if (timerBar) timerBar.style.width = '100%';
}

export function updateAnswers({ answered, total }) {
  const el = $('q-answered');
  if (el) el.textContent = `${answered} / ${total} answered`;
}

export function showReveal(msg) {
  const counts = Array.isArray(msg.counts) ? msg.counts : [];
  const numericCounts = [0, 1, 2, 3].map((i) => {
    const n = Number(counts[i]);
    return Number.isFinite(n) && n > 0 ? n : 0;
  });
  const max = Math.max(0, ...numericCounts);

  setHidden($('reveal-bars'), false);
  barEls().forEach((bar, i) => {
    const count = numericCounts[i];
    const pct = max > 0 ? Math.max(4, (count / max) * 100) : 4;
    const fill = bar.querySelector('.bar-fill');
    if (fill) fill.style.height = `${pct}%`;
    const countEl = bar.querySelector('.bar-count');
    if (countEl) countEl.textContent = String(counts[i] ?? 0);
    const isCorrect = i === msg.correct;
    bar.classList.toggle('correct', isCorrect);
    bar.classList.toggle('wrong', !isCorrect);
  });

  tileEls().forEach((tile, i) => {
    const isCorrect = i === msg.correct;
    tile.classList.toggle('correct', isCorrect);
    tile.classList.toggle('dim', !isCorrect);
    tile.classList.remove('wrong');
  });

  const explanation = $('q-explanation');
  if (explanation) {
    explanation.textContent = msg.explanation ?? '';
    explanation.hidden = false;
  }

  const answered = $('q-answered');
  if (answered) {
    const correctText = msg.choices?.[msg.correct] ?? '';
    answered.textContent = `Answer: ${correctText}`;
  }

  stopTimer();
  const timerEl = $('q-timer');
  if (timerEl) {
    timerEl.textContent = '0';
    timerEl.classList.remove('low');
  }
}

export function startTimer(endsAt, offset, limitSeconds) {
  stopTimer();
  const timerEl = $('q-timer');
  const timerBar = $('q-timer-bar');
  const divisorMs = (Number(limitSeconds) > 0 ? Number(limitSeconds) : 1) * 1000;

  function tick() {
    const remainingMs = endsAt - (Date.now() + offset);
    const seconds = Math.max(0, Math.ceil(remainingMs / 1000));
    if (timerEl) {
      timerEl.textContent = String(seconds);
      timerEl.classList.toggle('low', seconds <= 5);
    }
    if (timerBar) {
      timerBar.style.width = `${clamp((remainingMs / divisorMs) * 100, 0, 100)}%`;
    }
    if (remainingMs <= 0) {
      stopTimer();
    }
  }

  tick();
  if (timerId === null && endsAt - (Date.now() + offset) > 0) {
    timerId = setInterval(tick, 250);
  }
}

export function stopTimer() {
  if (timerId !== null) {
    clearInterval(timerId);
    timerId = null;
  }
}
