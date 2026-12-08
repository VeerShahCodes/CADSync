/**
 * Shared WebSocket client for CodeHoot pages.
 *
 * Connects to the same host and port that served the page, using ws:// or
 * wss:// to match the page protocol. Reconnects automatically after a
 * non-intentional close.
 */

const RECONNECT_DELAY_MS = 1500;

/**
 * Build the WebSocket URL from the current page location.
 * @returns {string} e.g. "ws://localhost:3000/"
 */
function buildUrl() {
  const scheme = window.location.protocol === 'https:' ? 'wss://' : 'ws://';
  return scheme + window.location.host + '/';
}

/**
 * Open a WebSocket connection with auto-reconnect.
 *
 * @param {object} handlers
 * @param {() => void} handlers.onOpen Called on every successful open, including reconnects.
 * @param {(msg: object) => void} handlers.onMessage Called with each parsed JSON message.
 * @param {() => void} handlers.onClose Called each time the socket closes.
 * @returns {{ send: (msg: object) => boolean, close: () => void }}
 *   `send` returns true if the message was sent, false if dropped (socket not open).
 *   `close` stops reconnecting and closes the socket.
 */
export function connect({ onOpen, onMessage, onClose }) {
  let ws = null;
  let closedOnPurpose = false;
  let reconnectTimer = null;

  /**
   * Run a page callback, logging any error it throws instead of breaking the socket.
   * @param {string} name Callback name, used in the log message.
   * @param {Function} fn Callback to run.
   * @param {...any} args Arguments passed to the callback.
   */
  function callSafely(name, fn, ...args) {
    if (typeof fn !== 'function') return;
    try {
      fn(...args);
    } catch (err) {
      console.error(`socket: ${name} threw`, err);
    }
  }

  /** Schedule one reconnect attempt. Never schedules more than one timer. */
  function scheduleReconnect() {
    if (closedOnPurpose || reconnectTimer !== null) return;
    reconnectTimer = setTimeout(() => {
      reconnectTimer = null;
      if (!closedOnPurpose) open();
    }, RECONNECT_DELAY_MS);
  }

  /** Create a new socket and wire its event handlers. */
  function open() {
    try {
      ws = new WebSocket(buildUrl());
    } catch (err) {
      console.error('socket: failed to create WebSocket', err);
      ws = null;
      scheduleReconnect();
      return;
    }

    const socket = ws;

    socket.onopen = () => {
      callSafely('onOpen', onOpen);
    };

    socket.onmessage = (event) => {
      let obj;
      try {
        obj = JSON.parse(event.data);
      } catch (err) {
        console.warn('socket: ignoring malformed message', event.data);
        return;
      }
      callSafely('onMessage', onMessage, obj);
    };

    socket.onerror = () => {
      // The browser always follows an error with a close event, which handles reconnect.
    };

    socket.onclose = () => {
      if (ws === socket) ws = null;
      callSafely('onClose', onClose);
      scheduleReconnect();
    };
  }

  open();

  return {
    /**
     * Send a JSON-encoded message if the socket is open.
     * @param {object} msg Message object with a `type` field.
     * @returns {boolean} true if sent, false if dropped.
     */
    send(msg) {
      if (ws && ws.readyState === WebSocket.OPEN) {
        ws.send(JSON.stringify(msg));
        return true;
      }
      console.warn('socket: not open, dropped message', msg && msg.type);
      return false;
    },

    /**
     * Close the connection for good. Stops any pending reconnect.
     */
    close() {
      closedOnPurpose = true;
      if (reconnectTimer !== null) {
        clearTimeout(reconnectTimer);
        reconnectTimer = null;
      }
      if (ws) {
        ws.close();
      }
    },
  };
}
