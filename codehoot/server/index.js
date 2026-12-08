'use strict';

// CodeHoot server: static file server for ../public plus a ws WebSocket server
// on the same HTTP port. Game rules live in rooms.js; this file does routing,
// socket bookkeeping and question loading.

const fs = require('fs');
const http = require('http');
const path = require('path');
const { WebSocketServer, WebSocket } = require('ws');
const { Room } = require('./rooms');

const PUBLIC_DIR = path.resolve(__dirname, '..', 'public');
const DATA_DIR = path.join(__dirname, 'data');
const PORT = Number(process.env.PORT) || 3000;

// ---------------------------------------------------------------------------
// Question bank
// ---------------------------------------------------------------------------

function validateQuestion(q) {
  if (!q || typeof q !== 'object' || Array.isArray(q)) return 'not an object';
  if (typeof q.id !== 'string' || !q.id.trim()) return 'id must be a non-empty string';
  if (typeof q.text !== 'string' || !q.text.trim()) return 'text must be a non-empty string';
  if (q.code != null && (typeof q.code !== 'string' || q.code.length > 300)) {
    return 'code must be a string of at most 300 characters (or omitted/null)';
  }
  if (
    !Array.isArray(q.choices) ||
    q.choices.length !== 4 ||
    !q.choices.every((c) => typeof c === 'string' && c.trim().length > 0)
  ) {
    return 'choices must be exactly 4 non-empty strings';
  }
  if (!Number.isInteger(q.answer) || q.answer < 0 || q.answer > 3) {
    return 'answer must be an integer 0..3';
  }
  if (!Number.isInteger(q.timeLimit) || q.timeLimit < 5 || q.timeLimit > 60) {
    return 'timeLimit must be an integer 5..60';
  }
  if (typeof q.explanation !== 'string' || !q.explanation.trim()) {
    return 'explanation must be a non-empty string';
  }
  return null;
}

function loadQuestions() {
  const bank = [];
  let files;
  try {
    files = fs
      .readdirSync(DATA_DIR)
      .filter((f) => f.toLowerCase().endsWith('.json'))
      .sort();
  } catch (err) {
    console.warn(`Could not read question folder ${DATA_DIR}: ${err.message}`);
    return bank;
  }

  for (const file of files) {
    let data;
    try {
      data = JSON.parse(fs.readFileSync(path.join(DATA_DIR, file), 'utf8'));
    } catch (err) {
      console.warn(`Skipping ${file}: invalid JSON (${err.message})`);
      continue;
    }
    if (!Array.isArray(data)) {
      console.warn(`Skipping ${file}: top level must be a JSON array`);
      continue;
    }
    for (const q of data) {
      const problem = validateQuestion(q);
      if (problem) {
        const id = q && typeof q === 'object' && q.id != null ? String(q.id) : '(no id)';
        console.warn(`Skipping question ${id} in ${file}: ${problem}`);
        continue;
      }
      bank.push({ ...q, code: q.code ? q.code : null });
    }
  }
  return bank;
}

const BANK = loadQuestions();

function shuffle(items) {
  const a = items.slice();
  for (let i = a.length - 1; i > 0; i--) {
    const j = Math.floor(Math.random() * (i + 1));
    [a[i], a[j]] = [a[j], a[i]];
  }
  return a;
}

// ---------------------------------------------------------------------------
// Static file server
// ---------------------------------------------------------------------------

const MIME = {
  '.html': 'text/html; charset=utf-8',
  '.js': 'text/javascript; charset=utf-8',
  '.css': 'text/css; charset=utf-8',
  '.json': 'application/json; charset=utf-8',
  '.png': 'image/png',
  '.svg': 'image/svg+xml',
  '.ico': 'image/x-icon',
  '.txt': 'text/plain; charset=utf-8',
};

function sendText(res, status, body) {
  res.writeHead(status, { 'Content-Type': 'text/plain; charset=utf-8' });
  res.end(body);
}

function serveStatic(req, res) {
  if (req.method !== 'GET' && req.method !== 'HEAD') {
    res.writeHead(405, { Allow: 'GET, HEAD' });
    res.end();
    return;
  }

  let pathname;
  try {
    pathname = decodeURIComponent(new URL(req.url, 'http://localhost').pathname);
  } catch {
    sendText(res, 400, 'Bad request');
    return;
  }
  if (pathname.includes('\0')) {
    sendText(res, 400, 'Bad request');
    return;
  }
  if (pathname === '/' || pathname.endsWith('/')) pathname += 'index.html';

  // Resolve inside PUBLIC_DIR and refuse anything that escapes it.
  const filePath = path.resolve(PUBLIC_DIR, '.' + pathname);
  if (!filePath.startsWith(PUBLIC_DIR + path.sep)) {
    sendText(res, 403, 'Forbidden');
    return;
  }

  fs.stat(filePath, (statErr, stat) => {
    if (statErr || !stat.isFile()) {
      sendText(res, 404, 'Not found');
      return;
    }
    const type = MIME[path.extname(filePath).toLowerCase()] || 'application/octet-stream';
    res.writeHead(200, {
      'Content-Type': type,
      'Content-Length': stat.size,
      'Cache-Control': 'no-cache',
    });
    if (req.method === 'HEAD') {
      res.end();
      return;
    }
    const stream = fs.createReadStream(filePath);
    stream.on('error', () => res.destroy());
    stream.pipe(res);
  });
}

const server = http.createServer(serveStatic);

// ---------------------------------------------------------------------------
// Room registry and socket routing
// ---------------------------------------------------------------------------

// code -> { code, room, hostWs, sockets: Map<playerId, ws>, send }
const rooms = new Map();

function sendRaw(ws, msg) {
  if (ws && ws.readyState === WebSocket.OPEN) ws.send(JSON.stringify(msg));
}

function reply(ws, message) {
  sendRaw(ws, { type: 'error', message });
}

// Maps Room recipients ('host' | 'all' | 'p:<id>') to real sockets.
function route(rec, recipient, msg) {
  if (recipient === 'host') {
    sendRaw(rec.hostWs, msg);
  } else if (recipient === 'all') {
    sendRaw(rec.hostWs, msg);
    for (const ws of rec.sockets.values()) sendRaw(ws, msg);
  } else if (typeof recipient === 'string' && recipient.startsWith('p:')) {
    sendRaw(rec.sockets.get(recipient.slice(2)), msg);
  }
}

function newCode() {
  let code;
  do {
    code = String(100000 + Math.floor(Math.random() * 900000));
  } while (rooms.has(code));
  return code;
}

function broadcastLobby(rec) {
  if (rec.room.phase !== 'lobby') return;
  rec.send('all', {
    type: 'room:lobby',
    players: rec.room.players.map((p) => ({ id: p.id, name: p.name })),
  });
}

function hostRoom(ws) {
  const rec = ws.session.hosting ? rooms.get(ws.session.hostCode) : null;
  if (!rec || rec.hostWs !== ws) throw new Error('Only the host of this room can do that');
  return rec;
}

function createRoom(ws, msg) {
  if (ws.session.hosting) throw new Error('This connection is already hosting a room');
  if (ws.session.code) throw new Error('This connection is already a player in a room');
  if (BANK.length === 0) throw new Error('No questions are available on the server');

  let requested = Number(msg.questionCount);
  if (msg.questionCount === undefined || msg.questionCount === null || !Number.isFinite(requested)) {
    requested = 10;
  }
  requested = Math.min(30, Math.max(1, Math.floor(requested)));

  // Random sample of the bank, then play it in shuffled order.
  const count = Math.min(requested, BANK.length);
  const questions = shuffle(shuffle(BANK).slice(0, count));

  const code = newCode();
  const rec = { code, room: null, hostWs: ws, sockets: new Map(), send: null };
  rec.send = (recipient, message) => route(rec, recipient, message);
  rec.room = new Room({ code, questions, send: rec.send });
  rooms.set(code, rec);

  ws.session.hosting = true;
  ws.session.hostCode = code;
  sendRaw(ws, {
    type: 'room:created',
    code,
    questionCount: rec.room.questionCount,
    joinUrl: `/player.html?code=${code}`,
  });
}

function joinRoom(ws, msg) {
  if (ws.session.hosting) throw new Error('A host connection cannot also join as a player');
  if (ws.session.code) throw new Error('This connection has already joined a room');

  const code = String(msg.code == null ? '' : msg.code).trim();
  const rec = rooms.get(code);
  if (!rec) throw new Error('No room with that code');

  const name = typeof msg.name === 'string' ? msg.name : '';
  const requestedId = typeof msg.playerId === 'string' && msg.playerId ? msg.playerId : undefined;

  // Throws Error(message) on bad or duplicate name, or when full.
  const joined = rec.room.join(name, requestedId);
  const playerId = joined.playerId;

  // A rejoin with the same playerId from a new socket takes over the old one.
  const previous = rec.sockets.get(playerId);
  if (previous && previous !== ws) {
    previous.session.code = null;
    previous.session.playerId = null;
    reply(previous, 'You rejoined the game from another connection');
  }

  rec.sockets.set(playerId, ws);
  ws.session.code = code;
  ws.session.playerId = playerId;

  const me = rec.room.players.find((p) => p.id === playerId);
  sendRaw(ws, {
    type: 'room:joined',
    playerId,
    code,
    name: joined.name,
    phase: rec.room.phase,
    score: me ? me.score : 0,
  });
  broadcastLobby(rec);
}

function handleMessage(ws, msg) {
  switch (msg.type) {
    case 'host:create':
      return createRoom(ws, msg);

    case 'player:join':
      return joinRoom(ws, msg);

    case 'host:start':
      return hostRoom(ws).room.start();
    case 'host:reveal':
      return hostRoom(ws).room.reveal();
    case 'host:next':
      return hostRoom(ws).room.next();
    case 'host:end':
      return hostRoom(ws).room.end();

    case 'player:answer': {
      if (!ws.session.code) throw new Error('Join a room first');
      const rec = rooms.get(ws.session.code);
      if (!rec) throw new Error('That room no longer exists');
      return rec.room.answer(ws.session.playerId, msg.choice);
    }

    default:
      throw new Error(`Unknown message type: ${msg.type}`);
  }
}

function handleClose(ws) {
  const s = ws.session;

  if (s.hosting) {
    s.hosting = false;
    const rec = rooms.get(s.hostCode);
    if (rec && rec.hostWs === ws) {
      rec.send('all', { type: 'room:closed', reason: 'The host closed the room' });
      try {
        rec.room.destroy();
      } catch (err) {
        console.error(`Error destroying room ${rec.code}: ${err.message}`);
      }
      for (const playerWs of rec.sockets.values()) {
        playerWs.session.code = null;
        playerWs.session.playerId = null;
      }
      rec.sockets.clear();
      rooms.delete(rec.code);
      console.log(`Room ${rec.code} closed (host disconnected)`);
    }
    return;
  }

  if (s.code) {
    const rec = rooms.get(s.code);
    const playerId = s.playerId;
    s.code = null;
    s.playerId = null;
    // Only act if this socket is still the current one for that player
    // (a rejoin may already have replaced it).
    if (rec && rec.sockets.get(playerId) === ws) {
      rec.sockets.delete(playerId);
      try {
        rec.room.leave(playerId);
      } catch (err) {
        console.error(`Error removing player ${playerId} from ${rec.code}: ${err.message}`);
      }
      broadcastLobby(rec);
    }
  }
}

// ---------------------------------------------------------------------------
// WebSocket server
// ---------------------------------------------------------------------------

const wss = new WebSocketServer({ server });

wss.on('connection', (ws) => {
  ws.session = { hosting: false, hostCode: null, code: null, playerId: null };
  ws.on('error', () => {}); // connection errors are handled by 'close'

  ws.on('message', (data) => {
    let msg;
    try {
      msg = JSON.parse(data.toString());
    } catch {
      reply(ws, 'Malformed JSON');
      return;
    }
    if (!msg || typeof msg !== 'object' || Array.isArray(msg) || typeof msg.type !== 'string') {
      reply(ws, 'Message must be an object with a string "type"');
      return;
    }
    try {
      handleMessage(ws, msg);
    } catch (err) {
      // Room and validation errors carry user-facing messages.
      reply(ws, err instanceof Error ? err.message : 'Something went wrong');
    }
  });

  ws.on('close', () => {
    try {
      handleClose(ws);
    } catch (err) {
      console.error(`Error handling socket close: ${err.message}`);
    }
  });
});

// ---------------------------------------------------------------------------
// Start
// ---------------------------------------------------------------------------

// ws re-emits listen errors on the WebSocketServer, so handle both.
function onListenError(err) {
  if (err.code === 'EADDRINUSE') {
    console.error(`Port ${PORT} is already in use. Set PORT to another value and retry.`);
  } else {
    console.error(`Server error: ${err.message}`);
  }
  process.exit(1);
}
server.on('error', onListenError);
wss.on('error', onListenError);

server.listen(PORT, () => {
  console.log(`CodeHoot is running. Open http://localhost:${PORT} in a browser.`);
  console.log(`Loaded ${BANK.length} questions from ${DATA_DIR}`);
});
