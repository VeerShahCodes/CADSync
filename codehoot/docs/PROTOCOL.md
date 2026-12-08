# CodeHoot protocol and shared contract

This is the contract every part of the project follows. If something here conflicts with your own idea, follow this file and mention the conflict in your report.

## Overview

- Node.js server (`server/`) serves the static client from `public/` and runs a WebSocket server on the same HTTP port (default 3000).
- Client pages: `public/index.html` (landing), `public/host.html` (host projector view), `public/player.html` (phone view).
- All WebSocket messages are JSON objects with a `type` string field. Lowercase `namespace:action` names.
- Server is authoritative for timing, scoring and room state. Clients only render and send inputs.
- No build step, no frameworks, no CDN links. Plain HTML, CSS and ES modules (`<script type="module">`).

## Server modules

### `server/rooms.js`

Pure game logic, no sockets, no `ws` import. Fully testable.

```js
// Points for one answer. Wrong answer = 0. Correct = round(1000 * (1 - elapsed / (2 * limit))),
// with elapsed clamped to [0, limit]. So instant = 1000, at the limit = 500.
computePoints(correct, elapsedMs, limitMs) -> integer

class Room {
  constructor({
    code,            // string, 6 digits
    questions,       // array of validated question objects (see schema below)
    send,            // (recipient, message) => void
    now = Date.now,
    setTimer = setTimeout,
    clearTimer = clearTimeout,
  })
  // recipient is 'host' | 'all' | 'p:<playerId>'

  join(name, playerId?)   -> { playerId, name }   // throws Error(message) on bad/duplicate name
  leave(playerId)         // lobby: removes player; in-game: marks disconnected (score kept)
  start()                 // lobby -> first question; requires >= 1 connected player
  answer(playerId, choice)// only in phase 'question'; ignores late or repeat answers
  reveal()                // question -> reveal (also called automatically on timeout or when all connected players answered)
  next()                  // reveal -> leaderboard; leaderboard -> next question or end
  end()                   // any in-game phase -> ended
  destroy()               // cancel all timers; no more sends

  get phase()             // 'lobby' | 'question' | 'reveal' | 'leaderboard' | 'ended'
  get players()           // [{ id, name, score, connected }] in join order
  get questionCount()     // number of questions this room will play
}
```

Room does not know about sockets. The server maps `'host'`, `'all'` and `'p:<id>'` to real sockets.

Rules:
- Names: trimmed, 1 to 20 characters, unique case-insensitively within a room. A rejoin with a matching `playerId` reconnects that player (same score) regardless of name.
- Room player limit: 100.
- Question timer: `startedAt = now()` when `game:question` is sent. Answers after `startedAt + timeLimit*1000` are ignored. Timeout triggers `reveal()`.
- Auto-reveal: when every connected player has answered.
- Player answer `choice` must be an integer 0..3; anything else ignored.
- Scores are added at reveal time. Ranking: sort by score descending, ties broken by join order. Rank is `index + 1`.

### `server/index.js`

HTTP static server (path traversal guarded, correct MIME types, `/` maps to `index.html`), `ws` WebSocketServer, room registry `Map<code, Room>`, message routing. Loads questions from every `server/data/*.json` file (sorted filename order), validates them, skips invalid ones with a console warning.

Host socket creates a room. When the host socket closes, the room is closed: all players receive `room:closed` and the room is destroyed.

## Question schema (`server/data/*.json`)

Each file contains a JSON array of questions:

```json
{
  "id": "basics-01",
  "text": "What does `len([1, 2, 3])` return in Python?",
  "code": "optional snippet, may be omitted or null",
  "choices": ["0", "2", "3", "Error"],
  "answer": 2,
  "timeLimit": 20,
  "explanation": "Short one or two sentence explanation shown on reveal."
}
```

Rules: `choices` has exactly 4 non-empty strings. `answer` is an integer 0..3. `timeLimit` is an integer 5..60 (seconds). `text` and `explanation` are non-empty. `code` is optional, at most 300 characters, multi-line allowed.

## Messages

### Client to server

| type | fields | when |
|---|---|---|
| `host:create` | `questionCount` (integer 1..30, default 10) | host page connects |
| `player:join` | `code` (string), `name` (string), `playerId` (string, optional) | player submits join form, or on reconnect |
| `host:start` | none | host presses Start in lobby |
| `host:reveal` | none | host ends the question early |
| `host:next` | none | host advances (reveal -> leaderboard, leaderboard -> next question or end) |
| `host:end` | none | host ends the game early |
| `player:answer` | `choice` (integer 0..3) | player taps an answer |

### Server to client

| type | recipient | fields |
|---|---|---|
| `room:created` | host | `code`, `questionCount`, `joinUrl` (path only, e.g. `/player.html?code=123456`) |
| `room:joined` | player | `playerId`, `code`, `name`, `phase`, `score` |
| `room:lobby` | all | `players`: `[{id, name}]` (sent on every join or leave while in lobby, and on any change) |
| `room:closed` | all | `reason` (string) |
| `error` | sender only | `message` (string). Examples: bad code, name taken, room full, not your turn |
| `game:question` | all | `index` (0-based), `total`, `text`, `code` (string or null), `choices` (4 strings), `timeLimit` (seconds), `endsAt` (server epoch ms), `serverTime` (server epoch ms at send) |
| `game:answers` | host | `answered`, `total` (connected players) |
| `game:reveal` | all | `index`, `correct` (0..3), `counts` (4 integers, host-side bar data), `choices`, `explanation` |
| `player:result` | one player | `answered` (bool), `correct` (bool), `points`, `score`, `rank` (sent right after `game:reveal`) |
| `game:leaderboard` | all | `index`, `total`, `top`: up to 5 of `{id, name, score, rank}` |
| `game:end` | all | `ranking`: all players of `{id, name, score, rank}`, sorted by rank |

Notes:
- Clients compute the countdown as `endsAt - (Date.now() + offset)` where `offset = serverTime - Date.now()` captured when the message arrived. Do not trust the client clock otherwise.
- A player who answers before the reveal gets no feedback until `player:result`. The phone may show "locked in" in the meantime.
- Clients must treat unknown message types as no-ops.

## Phone and host states

Player phone screens (ids in `public/player.html`): `screen-join`, `screen-wait`, `screen-answer`, `screen-locked`, `screen-result`, `screen-end`. Plus `#p-status` (connection banner).

Host screens (ids in `public/host.html`): `screen-connecting`, `screen-lobby`, `screen-question`, `screen-leaderboard`, `screen-end`. Plus the shared footer `#host-footer` with `#btn-advance` and `#btn-end`, `#toast` and `#connection-status`.

## DOM ids (host.html)

- lobby: `#room-code`, `#join-url`, `#lobby-players` (container of player chips), `#lobby-count`, `#btn-start`
- question: `#q-progress`, `#q-timer`, `#q-timer-bar` (its width is set as a percentage), `#q-text`, `#q-code` (pre), `#q-choices` (4 children `.tile` with `data-index` 0..3), `#q-answered`, `#reveal-bars` (4 children `.bar` each with `.bar-fill` and `.bar-count`), `#q-explanation`
- leaderboard: `#lb-title`, `#lb-list` (ol)
- end: `#podium` (container), `#final-list` (ol), `#btn-new` (link to `/`)
- `#btn-advance` label: "Reveal answer" during question, "Show leaderboard" during reveal, "Next question" or "Finish" during leaderboard.

## DOM ids (player.html)

- join: `#join-form`, `#join-code`, `#join-name`, `#join-error`, `#btn-join`
- wait: `#wait-name`, `#wait-msg`
- answer: `#p-timer-bar`, `#p-choices` (4 `button.choice` with `data-index` 0..3)
- locked: `#locked-msg`
- result: `#result-icon`, `#result-title`, `#result-points`, `#result-score`, `#result-rank`
- end: `#end-rank`, `#end-score`
- `#p-status` shows connection status text

## JS module exports

- `public/js/common/socket.js`: `export function connect({ onOpen, onMessage, onClose })` returns `{ send(msg), close() }`. Auto-reconnects every 1.5 s after a close and calls `onOpen` again on each successful open so the page can re-send create or join. `send` JSON-encodes the object and drops it if the socket is not open.
- `public/js/host/question-view.js`: `export function showQuestion(msg, total)`, `export function updateAnswers({ answered, total })`, `export function showReveal(msg)`, `export function startTimer(endsAt, offset, limitSeconds)`, `export function stopTimer()`
- `public/js/host/leaderboard-view.js`: `export function showLeaderboard(msg)`, `export function showPodium(msg)`
- `public/js/host/host.js`: entry module for host.html. Owns screen switching, lobby, footer buttons and wiring.
- `public/js/player/player.js`: entry module for player.html. Owns all phone screens.
- `public/js/landing.js`: entry for index.html.

## Style

- Palette (defined in `public/css/base.css` as custom properties): background `#0d1117`, surface `#161b22`, text `#e6edf3`, muted `#8b949e`, accent `#58a6ff`, and the four answer colours: red `#e21b3c` (triangle), blue `#1368ce` (diamond), yellow `#d89e00` (circle), green `#26890c` (square). Shapes are unicode `▲ ◆ ● ■`.
- Monospace for code: `ui-monospace, Consolas, "Cascadia Code", monospace`.
- Mobile first for player pages. Host page is designed for a 1920x1080 projector and must still work at 1280 wide.
- Theme name: CodeHoot. Programming-themed copy and questions (Python, JavaScript, C, Git, SQL, algorithms, Big O, web, etc.).
