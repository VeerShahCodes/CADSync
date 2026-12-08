# CodeHoot

CodeHoot is a Kahoot-style live quiz for programming topics. The host puts the big screen on a projector, players join on their phones with a 6-digit code, and everyone races to answer Python, JavaScript, C, Git, SQL, algorithms and more.

Scoring is speed-based: an instant correct answer is worth 1000 points, a correct answer at the time limit is worth 500, and a wrong answer is worth 0.

## Requirements

- Node.js 18 or newer

## Quick start

Open PowerShell in the project folder, then run:

```powershell
cd server
```

```powershell
npm install
```

```powershell
npm start
```

Then open http://localhost:3000 in your browser.

## How to play

1. The host opens the landing page and chooses how many questions to play.
2. The host shares the 6-digit room code on screen.
3. Players join at `/player.html` or through the landing page by typing the code and a name.
4. The host presses Start.
5. Each question is timed. Players tap their answer on their phone. Once everyone has answered (or the timer runs out), the host reveals the answer and its explanation.
6. The leaderboard shows the top five players. Press Next to continue.
7. After the last question, the final podium shows the ranking.

## Adding questions

Questions live in `server/data/*.json`. Each file holds a JSON array of questions, and the files are loaded in filename order. Invalid questions are skipped with a warning in the server console.

```json
[
  {
    "id": "basics-01",
    "text": "What does `len([1, 2, 3])` return in Python?",
    "code": "optional snippet, may be omitted or null",
    "choices": ["0", "2", "3", "Error"],
    "answer": 2,
    "timeLimit": 20,
    "explanation": "Short one or two sentence explanation shown on reveal."
  }
]
```

Rules:

- `choices` has exactly 4 non-empty strings.
- `answer` is an integer from 0 to 3 (the index of the correct choice).
- `timeLimit` is an integer from 5 to 60 seconds.
- `text` and `explanation` are non-empty. `code` is optional, up to 300 characters, and may be multi-line.

The full contract is in [docs/PROTOCOL.md](docs/PROTOCOL.md).

## Running the tests

From the `server` folder:

```powershell
npm test
```

The `test` script runs `node --test` on `../tests/`. You can also run the tests from the project root:

```powershell
node --test tests/
```

## Project layout

```text
codehoot/
├── docs/
│   └── PROTOCOL.md        # shared contract: messages, schema, DOM ids
├── public/                # static client: index.html, host.html, player.html, css/, js/
├── server/
│   ├── index.js           # HTTP static server, WebSocket server, message routing
│   ├── rooms.js           # pure game logic (no sockets)
│   ├── package.json
│   └── data/              # question files, *.json
├── tests/                 # node:test suites
└── README.md
```

## Architecture

- **Server is authoritative.** Timing, scoring and room state live on the server. Clients only render and send inputs.
- **`server/rooms.js` is pure logic.** It has no sockets and no `ws` import, so it is easy to test.
- **Plain WebSocket messages.** Every message is a JSON object with a `type` field. See [docs/PROTOCOL.md](docs/PROTOCOL.md) for the full list.
- **No build step.** Plain HTML, CSS and ES modules, with no frameworks and no CDN links.

## Known limitations

- Host reconnect is not supported. If the host's connection closes, the room closes and all players are disconnected.
- Data is in memory only. Rooms and scores are lost when the server restarts.
- There are no accounts.
- The dev server does not use HTTPS.

## Credits and licence

Built as a team project for programming quizzes. Licence: not yet decided.

CodeHoot is not affiliated with Kahoot!
