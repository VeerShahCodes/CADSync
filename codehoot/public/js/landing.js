// Landing page wiring: host button and join form.

const hostButton = document.getElementById('btn-host');
const countSelect = document.getElementById('count');
const joinForm = document.getElementById('join-form');
const codeInput = document.getElementById('code');
const joinError = document.getElementById('join-error');

const ALLOWED_COUNTS = new Set(['5', '10', '15', '20', '30']);
const CODE_PATTERN = /^\d{6}$/;

function showJoinError(message) {
  joinError.textContent = message;
  codeInput.setAttribute('aria-invalid', 'true');
  codeInput.focus();
}

function clearJoinError() {
  joinError.textContent = '';
  codeInput.removeAttribute('aria-invalid');
}

hostButton.addEventListener('click', () => {
  const value = countSelect.value;
  const count = ALLOWED_COUNTS.has(value) ? value : '10';
  window.location.href = `/host.html?n=${count}`;
});

joinForm.addEventListener('submit', (event) => {
  event.preventDefault();

  const code = codeInput.value.trim();
  if (!CODE_PATTERN.test(code)) {
    showJoinError('Enter the 6-digit game code (numbers only).');
    return;
  }

  clearJoinError();
  window.location.href = `/player.html?code=${code}`;
});

codeInput.addEventListener('input', () => {
  if (joinError.textContent) {
    clearJoinError();
  }
});
