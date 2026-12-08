'use strict';
/*
 * CodeHoot game logic: rooms, players, scoring and phases. No sockets.
 * The server maps the recipients 'host', 'all' and 'p:<id>' to real sockets.
 *
 * Phases: lobby -> question -> reveal -> leaderboard -> question ... -> ended
 *
 * Message flow (see docs/PROTOCOL.md):
 *   join()       -> room:joined (player), room:lobby (all, lobby only)
 *   leave()      -> room:lobby (all, lobby only)
 *   start()      -> game:question (all), game:answers (host)
 *   answer()     -> game:answers (host); reveal() once every connected player answered
 *   reveal()     -> game:reveal (all), player:result (each player)
 *   next()       -> reveal: game:leaderboard (all)
 *                   leaderboard: game:question for the next question, or end()
 *   end()        -> game:end (all)
 *   timeout      -> reveal() via the injected timer
 */

const crypto = require('crypto');

const MAX_PLAYERS = 100;
const MAX_NAME_LENGTH = 20;
const IN_GAME_PHASES = ['question', 'reveal', 'leaderboard'];

// Points for one answer. Wrong = 0. Correct = round(1000 * (1 - elapsed / (2 * limit))),
// with elapsed clamped to [0, limit]. Instant = 1000, at the limit = 500.
function computePoints(correct, elapsedMs, limitMs) {
  if (!correct) return 0;
  const elapsed = Math.min(Math.max(elapsedMs, 0), limitMs);
  return Math.round(1000 * (1 - elapsed / (2 * limitMs)));
}

class Room {
  constructor({
    code,
    questions,
    send,
    now = Date.now,
    setTimer = setTimeout,
    clearTimer = clearTimeout,
  }) {
    this.code = code;
    this._questions = questions;
    this._send = send;
    this.now = now;
    this.setTimer = setTimer;
    this.clearTimer = clearTimer;

    this._phase = 'lobby';
    this._players = []; // join order: { id, name, score, connected }
    this._index = -1;
    this._answers = new Map(); // playerId -> { choice, elapsed }
    this._startedAt = 0;
    this._endsAt = 0;
    this._timer = null;
    this._destroyed = false;
  }

  // ---- public API ----

  join(name, playerId) {
    // Reconnect: a known playerId reattaches to the same player, keeping the score.
    if (playerId !== undefined && playerId !== null) {
      const existing = this._players.find((p) => p.id === playerId);
      if (existing) {
        existing.connected = true;
        this._announceJoin(existing);
        return { playerId: existing.id, name: existing.name };
      }
    }

    const clean = typeof name === 'string' ? name.trim() : '';
    if (clean.length === 0) throw new Error('Please enter a name');
    if (clean.length > MAX_NAME_LENGTH) {
      throw new Error(`Name must be ${MAX_NAME_LENGTH} characters or fewer`);
    }
    if (this._phase !== 'lobby') throw new Error('The game has already started');
    if (this._players.length >= MAX_PLAYERS) throw new Error('This room is full');

    const lower = clean.toLowerCase();
    if (this._players.some((p) => p.name.toLowerCase() === lower)) {
      throw new Error('That name is already taken in this room');
    }

    const player = { id: crypto.randomUUID(), name: clean, score: 0, connected: true };
    this._players.push(player);
    this._announceJoin(player);
    return { playerId: player.id, name: player.name };
  }

  leave(playerId) {
    const idx = this._players.findIndex((p) => p.id === playerId);
    if (idx === -1) return;

    if (this._phase === 'lobby') {
      this._players.splice(idx, 1);
      this._broadcastLobby();
      return;
    }
    // In game: keep the player and score, just mark as disconnected.
    this._players[idx].connected = false;
    this._maybeAutoReveal();
  }

  start() {
    if (this._phase !== 'lobby') throw new Error('The game has already started');
    if (!this._players.some((p) => p.connected)) {
      throw new Error('Need at least one player to start');
    }
    if (this._questions.length === 0) throw new Error('No questions loaded');
    this._startQuestion(0);
  }

  answer(playerId, choice) {
    if (this._phase !== 'question') return;
    if (!Number.isInteger(choice) || choice < 0 || choice > 3) return;
    if (!this._players.some((p) => p.id === playerId)) return;
    if (this._answers.has(playerId)) return;

    const now = this.now();
    if (now > this._endsAt) return;

    this._answers.set(playerId, { choice, elapsed: now - this._startedAt });
    this._emitAnswers();
    this._maybeAutoReveal();
  }

  reveal() {
    if (this._phase !== 'question') return;
    this._clearTimer();
    this._phase = 'reveal';

    const q = this._questions[this._index];
    const limitMs = q.timeLimit * 1000;

    const counts = [0, 0, 0, 0];
    for (const a of this._answers.values()) counts[a.choice] += 1;

    // Scores are added now. Disconnected players keep their score too.
    const outcome = new Map();
    for (const p of this._players) {
      const a = this._answers.get(p.id);
      const correct = Boolean(a) && a.choice === q.answer;
      const points = a ? computePoints(correct, a.elapsed, limitMs) : 0;
      p.score += points;
      outcome.set(p.id, { answered: Boolean(a), correct, points });
    }

    this._emit('all', {
      type: 'game:reveal',
      index: this._index,
      correct: q.answer,
      counts,
      choices: q.choices,
      explanation: q.explanation,
    });

    const rankOf = new Map(this._ranking().map((r) => [r.id, r.rank]));
    for (const p of this._players) {
      const o = outcome.get(p.id);
      this._emit(`p:${p.id}`, {
        type: 'player:result',
        answered: o.answered,
        correct: o.correct,
        points: o.points,
        score: p.score,
        rank: rankOf.get(p.id),
      });
    }
  }

  next() {
    if (this._phase === 'reveal') {
      this._phase = 'leaderboard';
      this._emit('all', {
        type: 'game:leaderboard',
        index: this._index,
        total: this._questions.length,
        top: this._ranking().slice(0, 5),
      });
      return;
    }
    if (this._phase === 'leaderboard') {
      if (this._index + 1 < this._questions.length) {
        this._startQuestion(this._index + 1);
      } else {
        this.end();
      }
      return;
    }
    throw new Error(`Cannot advance from phase "${this._phase}"`);
  }

  end() {
    if (!IN_GAME_PHASES.includes(this._phase)) {
      throw new Error(`Cannot end the game from phase "${this._phase}"`);
    }
    this._clearTimer();
    this._phase = 'ended';
    this._emit('all', { type: 'game:end', ranking: this._ranking() });
  }

  destroy() {
    this._clearTimer();
    this._destroyed = true;
  }

  get phase() {
    return this._phase;
  }

  get players() {
    return this._players.map((p) => ({
      id: p.id,
      name: p.name,
      score: p.score,
      connected: p.connected,
    }));
  }

  get questionCount() {
    return this._questions.length;
  }

  // ---- internals ----

  _emit(recipient, message) {
    if (!this._destroyed) this._send(recipient, message);
  }

  _announceJoin(player) {
    this._emit(`p:${player.id}`, {
      type: 'room:joined',
      playerId: player.id,
      code: this.code,
      name: player.name,
      phase: this._phase,
      score: player.score,
    });
    if (this._phase === 'lobby') this._broadcastLobby();
  }

  _broadcastLobby() {
    this._emit('all', {
      type: 'room:lobby',
      players: this._players.map((p) => ({ id: p.id, name: p.name })),
    });
  }

  _startQuestion(index) {
    const q = this._questions[index];
    this._phase = 'question';
    this._index = index;
    this._answers = new Map();
    this._startedAt = this.now();
    this._endsAt = this._startedAt + q.timeLimit * 1000;

    this._emit('all', {
      type: 'game:question',
      index,
      total: this._questions.length,
      text: q.text,
      code: q.code ? q.code : null,
      choices: q.choices,
      timeLimit: q.timeLimit,
      endsAt: this._endsAt,
      serverTime: this._startedAt,
    });
    this._emitAnswers();

    this._timer = this.setTimer(() => {
      this._timer = null;
      this.reveal();
    }, q.timeLimit * 1000);
  }

  _emitAnswers() {
    const connected = this._players.filter((p) => p.connected);
    const answered = connected.filter((p) => this._answers.has(p.id)).length;
    this._emit('host', { type: 'game:answers', answered, total: connected.length });
  }

  _maybeAutoReveal() {
    if (this._phase !== 'question') return;
    const connected = this._players.filter((p) => p.connected);
    if (connected.length > 0 && connected.every((p) => this._answers.has(p.id))) {
      this.reveal();
    }
  }

  // Sorted by score desc, ties by join order. Rank = position + 1.
  _ranking() {
    return this._players
      .map((p, joinIndex) => ({ p, joinIndex }))
      .sort((a, b) => (b.p.score - a.p.score) || (a.joinIndex - b.joinIndex))
      .map(({ p }, i) => ({ id: p.id, name: p.name, score: p.score, rank: i + 1 }));
  }

  _clearTimer() {
    if (this._timer !== null) {
      this.clearTimer(this._timer);
      this._timer = null;
    }
  }
}

module.exports = { computePoints, Room };
