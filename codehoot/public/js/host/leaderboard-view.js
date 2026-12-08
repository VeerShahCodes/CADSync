// Leaderboard and podium rendering for host.html.
// All user-supplied text goes through textContent; no innerHTML with names.

const ROW_DELAY_MS = 120;

function el(tag, className, text) {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (text !== undefined) node.textContent = text;
  return node;
}

function formatScore(score) {
  return Number(score).toLocaleString();
}

function makeRow(entry, className) {
  const li = el('li', className);
  li.append(
    el('span', 'lb-rank', String(entry.rank)),
    el('span', 'lb-name', String(entry.name)),
    el('span', 'lb-score', formatScore(entry.score))
  );
  return li;
}

function makePodiumColumn(entry, place) {
  const column = el('div', `podium-place podium-${place}`);
  column.append(
    el('span', 'podium-name', String(entry.name)),
    el('span', 'podium-score', formatScore(entry.score)),
    el('div', 'podium-block', String(place))
  );
  return column;
}

export function showLeaderboard(msg) {
  const title = document.getElementById('lb-title');
  const list = document.getElementById('lb-list');
  if (title) title.textContent = `Top players after question ${msg.index + 1} of ${msg.total}`;
  if (!list) return;

  const top = Array.isArray(msg.top) ? msg.top : [];
  list.replaceChildren();

  if (top.length === 0) {
    list.append(el('li', 'lb-empty', 'No players yet'));
    return;
  }

  top.forEach((entry, i) => {
    const className = i === 0 ? 'lb-row lb-top' : 'lb-row';
    const row = makeRow(entry, className);
    row.style.animationDelay = `${i * ROW_DELAY_MS}ms`;
    list.append(row);
  });
}

export function showPodium(msg) {
  const ranking = Array.isArray(msg.ranking) ? msg.ranking : [];
  const podium = document.getElementById('podium');
  const finalList = document.getElementById('final-list');

  if (podium) {
    // Display order left to right: 2nd, 1st, 3rd. Only places that exist are shown.
    const displayOrder = [1, 0, 2];
    const columns = displayOrder
      .filter((i) => i < ranking.length)
      .map((i) => makePodiumColumn(ranking[i], i + 1));
    podium.replaceChildren(...columns);
  }

  if (finalList) {
    finalList.replaceChildren(...ranking.map((entry) => makeRow(entry, 'lb-row')));
  }
}
