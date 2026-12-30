// Local example only. No network, file access or Steam integration.
(() => {
  const demo = document.querySelector('.sim');
  const button = demo.querySelector('#run-demo');
  const states = Array.from(demo.querySelectorAll('.game-state'));
  const stored = states.map(s => s.cloneNode(true));
  const labels = ['First in queue', 'Up next', 'Queued'];
  const check = document.createElement('template');
  check.innerHTML = '<svg width="20" height="20" viewBox="0 0 24 24" stroke="currentColor" fill="none" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="m4 12 5 5L20 6"/></svg>';
  button.hidden = false;
  button.addEventListener('click', () => {
    const active = demo.classList.toggle('queued');
    states.forEach((node, i) => {
      if (active) node.replaceChildren(check.content.cloneNode(true), labels[i]);
      else node.replaceChildren(...stored[i].cloneNode(true).childNodes);
    });
    demo.querySelector('#sim-title').textContent = active ? 'Download queue' : 'Scheduled updates';
    demo.querySelector('#status').textContent = active ? '3 games queued in this demo' : '3 games · 3.3 GB';
  });
})();
