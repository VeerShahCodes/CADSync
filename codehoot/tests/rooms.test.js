'use strict';

const { describe, it } = require('node:test');
const assert = require('node:assert/strict');
const { computePoints, Room } = require('../server/rooms.js');

const START_TIME = 1_000_000;
const CODE = '123456';

// Fake clock. now() reads a manually moved time. Timers only fire inside advance().
function createFakeClock(start = START_TIME) {
  let time = start;
  let nextId = 1;
  let seq = 0;
  let timers = [];

  return {
    now: () => time,
    setTimer(fn, ms) {
      const id = nextId++;
      timers.push({ id, due: time + ms, fn, seq: seq++ });
      return id;
    },
    clearTimer(id) {
      timers = timers.filter((t) => t.id !== id);
    },
    // Move time forward by ms, firing every timer that comes due, in due order.
    advance(ms) {
      const target = time + ms;
      for (;;) {
        let next = null;
        for (const t of timers) {
          if (t.due > target) continue;
          if (next === null || t.due < next.due || (t.due === next.due && t.seq < next.seq)) {
            next = t;
          }
        }
        if (next === null) break;
        timers = timers.filter((t) => t !== next);
        time = Math.max(time, next.due);
        next.fn();
      }
      time = Math.max(time, target);
    },
    // Move time forward WITHOUT firing timers (like a blocked event loop).
    jump(ms) {
      time += ms;
    },
    pendingTimers: () => timers.length,
  };
}

function defaultQuestions() {
  return [
    {
      id: 'q0',
      text: 'Question zero',
      code: null,
      choices: ['a0', 'a1', 'a2', 'a3'],
      answer: 2,
      timeLimit: 20,
      explanation: 'Zero is explained.',
    },
    {
      id: 'q1',
      text: 'Question one',
      code: 'print(1)',
      choices: ['b0', 'b1', 'b2', 'b3'],
      answer: 0,
      timeLimit: 10,
      explanation: 'One is explained.',
    },
    {
      id: 'q2',
      text: 'Question two',
      code: null,
      choices: ['c0', 'c1', 'c2', 'c3'],
      answer: 1,
      timeLimit: 20,
      explanation: 'Two is explained.',
    },
  ];
}

function makeGame(questions = defaultQuestions()) {
  const clock = createFakeClock();
  const sent = [];
  const room = new Room({
    code: CODE,
    questions,
    send: (recipient, message) => sent.push({ recipient, message }),
    now: clock.now,
    setTimer: clock.setTimer,
    clearTimer: clock.clearTimer,
  });
  // Returns the message objects of one type, optionally only for one recipient.
  const messages = (type, recipient) =>
    sent
      .filter((s) => s.message.type === type && (recipient === undefined || s.recipient === recipient))
      .map((s) => s.message);
  const lastOf = (type, recipient) => {
    const list = messages(type, recipient);
    return list[list.length - 1];
  };
  const playerOf = (id) => room.players.find((p) => p.id === id);
  return { room, clock, sent, messages, lastOf, playerOf };
}

describe('computePoints', () => {
  it('gives 1000 for an instant correct answer', () => {
    assert.equal(computePoints(true, 0, 20000), 1000);
  });

  it('gives 500 for a correct answer at the time limit', () => {
    assert.equal(computePoints(true, 20000, 20000), 500);
  });

  it('gives 750 for a correct answer halfway through the limit', () => {
    assert.equal(computePoints(true, 10000, 20000), 750);
  });

  it('gives 0 for a wrong answer', () => {
    assert.equal(computePoints(false, 0, 20000), 0);
    assert.equal(computePoints(false, 20000, 20000), 0);
  });

  it('clamps elapsed time beyond the limit to 500', () => {
    assert.equal(computePoints(true, 45000, 20000), 500);
  });

  it('clamps negative elapsed time to 1000', () => {
    assert.equal(computePoints(true, -5, 20000), 1000);
  });

  it('returns an integer', () => {
    assert.ok(Number.isInteger(computePoints(true, 3333, 20000)));
  });
});

describe('join', () => {
  it('returns a playerId and the trimmed name', () => {
    const { room } = makeGame();
    const res = room.join('  Ann  ');
    assert.equal(res.name, 'Ann');
    assert.equal(typeof res.playerId, 'string');
    assert.ok(res.playerId.length > 0);
  });

  it('accepts a name of exactly 20 characters', () => {
    const { room } = makeGame();
    assert.equal(room.join('a'.repeat(20)).name, 'a'.repeat(20));
  });

  it('throws on a duplicate name, case-insensitively', () => {
    const { room } = makeGame();
    room.join('Ann');
    assert.throws(() => room.join('ANN'), Error);
  });

  it('throws on an empty or whitespace-only name', () => {
    const { room } = makeGame();
    assert.throws(() => room.join(''), Error);
    assert.throws(() => room.join('   '), Error);
  });

  it('throws on a name longer than 20 characters', () => {
    const { room } = makeGame();
    assert.throws(() => room.join('a'.repeat(21)), Error);
  });

  it('broadcasts room:lobby to all players on join', () => {
    const { room, messages } = makeGame();
    const { playerId } = room.join('Ann');
    const lobby = messages('room:lobby', 'all');
    assert.equal(lobby.length, 1);
    assert.deepEqual(lobby[0].players, [{ id: playerId, name: 'Ann' }]);
  });

  it('sends room:joined to the player with phase lobby', () => {
    const { room, messages } = makeGame();
    const { playerId } = room.join('Ann');
    const joined = messages('room:joined', `p:${playerId}`);
    assert.equal(joined.length, 1);
    assert.equal(joined[0].playerId, playerId);
    assert.equal(joined[0].code, CODE);
    assert.equal(joined[0].name, 'Ann');
    assert.equal(joined[0].phase, 'lobby');
    assert.equal(joined[0].score, 0);
  });

  it('reports questionCount from the questions given', () => {
    const { room } = makeGame();
    assert.equal(room.questionCount, 3);
  });
});

describe('rejoin', () => {
  it('keeps score and reconnects the player with the same playerId', () => {
    const { room, messages, playerOf } = makeGame();
    const ann = room.join('Ann').playerId;
    const bob = room.join('Bob').playerId;
    room.start();
    room.answer(ann, 2); // instant correct, 1000 points
    room.answer(bob, 0); // wrong, auto reveal
    assert.equal(room.phase, 'reveal');
    assert.equal(playerOf(ann).score, 1000);

    room.leave(ann);
    assert.equal(playerOf(ann).connected, false);

    const res = room.join('Ann', ann);
    assert.equal(res.playerId, ann);
    assert.equal(playerOf(ann).connected, true);
    assert.equal(playerOf(ann).score, 1000);

    const joined = messages('room:joined', `p:${ann}`);
    const last = joined[joined.length - 1];
    assert.equal(last.phase, 'reveal');
    assert.equal(last.score, 1000);
  });
});

describe('start', () => {
  it('throws when there are no players', () => {
    const { room } = makeGame();
    assert.throws(() => room.start(), Error);
  });

  it('moves to the question phase and sends game:question with index 0', () => {
    const { room, clock, messages } = makeGame();
    room.join('Ann');
    const startedAt = clock.now();
    room.start();

    assert.equal(room.phase, 'question');
    const questions = messages('game:question', 'all');
    assert.equal(questions.length, 1);
    const q = questions[0];
    assert.equal(q.index, 0);
    assert.equal(q.total, 3);
    assert.equal(q.text, 'Question zero');
    assert.equal(q.code, null);
    assert.equal(q.choices.length, 4);
    assert.deepEqual(q.choices, ['a0', 'a1', 'a2', 'a3']);
    assert.equal(q.timeLimit, 20);
    assert.equal(q.serverTime, startedAt);
    // endsAt = serverTime + timeLimit * 1000 = START_TIME + 20 * 1000
    assert.equal(q.endsAt, q.serverTime + 20 * 1000);
    assert.equal(q.endsAt, START_TIME + 20000);
  });
});

describe('answer', () => {
  it('gives a correct instant answer 1000 points at reveal', () => {
    const { room, messages, playerOf } = makeGame();
    const ann = room.join('Ann').playerId;
    room.start();
    assert.equal(playerOf(ann).score, 0);

    room.answer(ann, 2); // single player, so this auto-reveals
    assert.equal(room.phase, 'reveal');
    const result = messages('player:result', `p:${ann}`)[0];
    assert.equal(result.answered, true);
    assert.equal(result.correct, true);
    assert.equal(result.points, 1000);
    assert.equal(result.points, computePoints(true, 0, 20000));
    assert.equal(result.score, 1000);
    assert.equal(result.rank, 1);
  });

  it('gives a wrong answer 0 points', () => {
    const { room, messages, playerOf } = makeGame();
    const ann = room.join('Ann').playerId;
    room.start();
    room.answer(ann, 0);
    const result = messages('player:result', `p:${ann}`)[0];
    assert.equal(result.answered, true);
    assert.equal(result.correct, false);
    assert.equal(result.points, 0);
    assert.equal(playerOf(ann).score, 0);
  });

  it('ignores a repeated answer from the same player', () => {
    const { room, messages, clock } = makeGame();
    const ann = room.join('Ann').playerId;
    room.join('Bob');
    room.start();
    room.answer(ann, 2);
    room.answer(ann, 0); // repeat, must be ignored
    assert.equal(room.phase, 'question');

    clock.advance(20000); // Bob never answers, so the timer reveals
    assert.equal(room.phase, 'reveal');
    const reveal = messages('game:reveal', 'all')[0];
    assert.deepEqual(reveal.counts, [0, 0, 1, 0]);
    const result = messages('player:result', `p:${ann}`)[0];
    assert.equal(result.correct, true);
    assert.equal(result.points, 1000);
  });

  it('ignores an answer that arrives after the deadline', () => {
    const { room, messages, clock } = makeGame();
    const ann = room.join('Ann').playerId;
    room.join('Bob');
    room.start();
    // Time passes past the 20 s deadline without the timer firing yet.
    clock.jump(20500);
    room.answer(ann, 2);
    assert.equal(room.phase, 'question');

    clock.advance(0); // now the overdue timer fires
    assert.equal(room.phase, 'reveal');
    const reveal = messages('game:reveal', 'all')[0];
    assert.deepEqual(reveal.counts, [0, 0, 0, 0]);
    const result = messages('player:result', `p:${ann}`)[0];
    assert.equal(result.answered, false);
    assert.equal(result.points, 0);
  });

  it('ignores invalid choices (4, -1, "a")', () => {
    const { room, messages, clock } = makeGame();
    const ann = room.join('Ann').playerId;
    room.start();
    room.answer(ann, 4);
    room.answer(ann, -1);
    room.answer(ann, 'a');
    assert.equal(room.phase, 'question', 'invalid choices must not auto-reveal');

    clock.advance(20000);
    assert.equal(room.phase, 'reveal');
    const result = messages('player:result', `p:${ann}`)[0];
    assert.equal(result.answered, false);
    assert.equal(result.points, 0);
  });
});

describe('reveal', () => {
  it('auto-reveals as soon as every connected player has answered', () => {
    const { room, messages, clock } = makeGame();
    const ann = room.join('Ann').playerId;
    const bob = room.join('Bob').playerId;
    room.start();
    room.answer(ann, 2);
    assert.equal(room.phase, 'question');
    room.answer(bob, 1);
    assert.equal(room.phase, 'reveal');
    assert.equal(messages('game:reveal', 'all').length, 1);

    // The question timer must have been cancelled, so no second reveal fires.
    clock.advance(30000);
    assert.equal(messages('game:reveal', 'all').length, 1);
  });

  it('reveals on timer expiry, not before, when someone did not answer', () => {
    const { room, messages, clock } = makeGame();
    const ann = room.join('Ann').playerId;
    room.join('Bob');
    room.start();
    room.answer(ann, 2);

    clock.advance(19999);
    assert.equal(room.phase, 'question');
    assert.equal(messages('game:reveal', 'all').length, 0);

    clock.advance(1);
    assert.equal(room.phase, 'reveal');
    assert.equal(messages('game:reveal', 'all').length, 1);
  });

  it('sends a game:reveal payload with counts, correct index and explanation', () => {
    const { room, messages, clock } = makeGame();
    const ann = room.join('Ann').playerId; // correct, instant
    const bob = room.join('Bob').playerId; // wrong
    const cat = room.join('Cat').playerId; // no answer
    room.start();
    room.answer(ann, 2);
    room.answer(bob, 0);
    clock.advance(20000); // Cat's timer expires

    const reveal = messages('game:reveal', 'all')[0];
    assert.equal(reveal.index, 0);
    assert.equal(reveal.correct, 2);
    assert.deepEqual(reveal.choices, ['a0', 'a1', 'a2', 'a3']);
    assert.equal(reveal.explanation, 'Zero is explained.');
    assert.equal(reveal.counts.length, 4);
    const total = reveal.counts.reduce((a, b) => a + b, 0);
    assert.equal(total, 2, 'counts sum to the number of answers');
    assert.deepEqual(reveal.counts, [1, 0, 1, 0]);
  });

  it('sends player:result to each player with answered flags and ranks', () => {
    const { room, messages, clock } = makeGame();
    const ann = room.join('Ann').playerId;
    const bob = room.join('Bob').playerId;
    const cat = room.join('Cat').playerId;
    room.start();
    room.answer(ann, 2); // 1000
    room.answer(bob, 0); // 0, wrong
    clock.advance(20000); // Cat unanswered

    const annR = messages('player:result', `p:${ann}`)[0];
    assert.deepEqual(
      { answered: annR.answered, correct: annR.correct, points: annR.points, score: annR.score, rank: annR.rank },
      { answered: true, correct: true, points: 1000, score: 1000, rank: 1 },
    );

    const bobR = messages('player:result', `p:${bob}`)[0];
    assert.deepEqual(
      { answered: bobR.answered, correct: bobR.correct, points: bobR.points, score: bobR.score, rank: bobR.rank },
      { answered: true, correct: false, points: 0, score: 0, rank: 2 },
    );

    // Tied at 0, so join order decides: Bob before Cat.
    const catR = messages('player:result', `p:${cat}`)[0];
    assert.deepEqual(
      { answered: catR.answered, correct: catR.correct, points: catR.points, score: catR.score, rank: catR.rank },
      { answered: false, correct: false, points: 0, score: 0, rank: 3 },
    );
  });
});

describe('next flow', () => {
  it('runs reveal, leaderboard, question, then end with a sorted ranking', () => {
    const { room, messages, clock } = makeGame(defaultQuestions().slice(0, 2));
    const ann = room.join('Ann').playerId;
    const bob = room.join('Bob').playerId;
    assert.equal(room.questionCount, 2);

    room.start();
    room.answer(ann, 2); // Q0 instant correct: Ann 1000
    room.answer(bob, 0); // Q0 wrong: Bob 0
    assert.equal(room.phase, 'reveal');

    room.next();
    assert.equal(room.phase, 'leaderboard');
    const lb = messages('game:leaderboard', 'all')[0];
    assert.equal(lb.total, 2);
    assert.ok(lb.top.length <= 5);
    assert.equal(lb.top[0].id, ann);
    assert.equal(lb.top[0].rank, 1);
    assert.equal(lb.top[1].id, bob);
    assert.equal(lb.top[1].rank, 2);

    room.next();
    assert.equal(room.phase, 'question');
    const q1 = messages('game:question', 'all')[1];
    assert.equal(q1.index, 1);
    assert.equal(q1.total, 2);
    assert.equal(q1.timeLimit, 10);
    assert.equal(q1.endsAt, q1.serverTime + 10000);

    clock.advance(5000);
    room.answer(ann, 1); // wrong
    room.answer(bob, 0); // correct at halfway: 750
    assert.equal(room.phase, 'reveal');
    room.next();
    room.next();
    assert.equal(room.phase, 'ended');

    const end = messages('game:end', 'all')[0];
    assert.equal(end.ranking.length, 2);
    assert.deepEqual(
      end.ranking.map((r) => ({ id: r.id, name: r.name, score: r.score, rank: r.rank })),
      [
        { id: ann, name: 'Ann', score: 1000, rank: 1 },
        { id: bob, name: 'Bob', score: 750, rank: 2 },
      ],
    );
  });

  it('breaks a final score tie by join order', () => {
    const { room, messages, clock } = makeGame(defaultQuestions().slice(0, 2));
    const ann = room.join('Ann').playerId;
    const bob = room.join('Bob').playerId;
    room.start();
    room.answer(ann, 0); // wrong
    room.answer(bob, 2); // Q0 instant correct: Bob 1000
    room.next();
    room.next();
    room.answer(ann, 0); // Q1 correct at elapsed 0: Ann 1000
    room.answer(bob, 1); // Q1 wrong
    room.next();
    room.next();
    assert.equal(room.phase, 'ended');
    clock.advance(0);
    const ranking = messages('game:end', 'all')[0].ranking;
    // Ann and Bob both end at 1000, so join order breaks the tie.
    assert.deepEqual(ranking.map((r) => r.rank), [1, 2]);
    assert.deepEqual(ranking.map((r) => r.score), [1000, 1000]);
    assert.equal(ranking[0].id, ann);
  });
});

describe('end', () => {
  it('sends game:end from the question phase', () => {
    const { room, messages } = makeGame();
    const ann = room.join('Ann').playerId;
    const bob = room.join('Bob').playerId;
    room.start();
    room.end();
    assert.equal(room.phase, 'ended');
    const end = messages('game:end', 'all');
    assert.equal(end.length, 1);
    assert.deepEqual(
      end[0].ranking.map((r) => r.id).sort(),
      [ann, bob].sort(),
    );
    assert.deepEqual(end[0].ranking.map((r) => r.rank), [1, 2]);
  });

  it('throws when called in the lobby', () => {
    const { room } = makeGame();
    room.join('Ann');
    assert.throws(() => room.end(), Error);
  });

  it('throws when next() is called in the question phase', () => {
    const { room } = makeGame();
    room.join('Ann');
    room.start();
    assert.equal(room.phase, 'question');
    assert.throws(() => room.next(), Error);
  });
});

describe('leave', () => {
  it('in the lobby removes the player and broadcasts room:lobby', () => {
    const { room, messages } = makeGame();
    const ann = room.join('Ann').playerId;
    const bob = room.join('Bob').playerId;
    room.leave(bob);
    assert.deepEqual(
      room.players.map((p) => p.id),
      [ann],
    );
    const lobby = messages('room:lobby', 'all');
    const last = lobby[lobby.length - 1];
    assert.deepEqual(last.players, [{ id: ann, name: 'Ann' }]);
  });

  it('in a game keeps the score, sets connected false, and auto-reveals if the rest answered', () => {
    const { room, messages, clock, playerOf } = makeGame();
    const ann = room.join('Ann').playerId;
    const bob = room.join('Bob').playerId;
    room.start();
    room.answer(ann, 2);
    room.answer(bob, 2); // both 1000, Q0 reveals automatically
    room.next();
    room.next(); // now Q1
    assert.equal(room.phase, 'question');
    assert.equal(playerOf(bob).score, 1000);

    room.answer(ann, 0); // Ann answers Q1, Bob has not
    assert.equal(room.phase, 'question');

    room.leave(bob);
    assert.equal(playerOf(bob).connected, false);
    assert.equal(playerOf(bob).score, 1000, 'score kept after leaving');
    assert.equal(room.phase, 'reveal', 'remaining connected player has answered');
    assert.equal(messages('game:reveal', 'all').length, 2);

    clock.advance(30000);
    assert.equal(messages('game:reveal', 'all').length, 2, 'no second reveal from the old timer');
  });
});

describe('destroy', () => {
  it('cancels all timers so later clock advances send nothing', () => {
    const { room, sent, clock } = makeGame();
    room.join('Ann');
    room.join('Bob');
    room.start();
    const before = sent.length;

    room.destroy();
    assert.equal(clock.pendingTimers(), 0);
    clock.advance(120000);
    assert.equal(sent.length, before);
  });
});
