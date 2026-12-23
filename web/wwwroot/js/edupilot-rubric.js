(() => {
  const editor = document.querySelector('[data-rubric-editor]');
  if (!editor) return;
  const required = 100;
  const rows = editor.querySelector('[data-rubric-rows]');
  const total = editor.querySelector('[data-rubric-total]');
  // An AI draft has a fixed list of criteria, so it has no add or remove buttons.
  const template = editor.querySelector('template');
  const add = editor.querySelector('[data-rubric-add]');
  let next = rows.children.length;

  function missing() {
    const points = [...rows.querySelectorAll('[data-rubric-points]')].reduce((sum, input) => sum + (Number(input.value) || 0), 0);
    return rows.children.length ? required - points : 0;
  }
  function refresh() {
    const rest = missing();
    total.textContent = !rows.children.length ? '' : `Total: ${required - rest} / ${required}`
      + (rest > 0 ? ` (${rest} missing)` : rest < 0 ? ` (${-rest} too many)` : ' ✓');
    total.classList.toggle('is-complete', rest === 0);
    total.classList.remove('is-error');
    if (add) add.disabled = rows.children.length >= 8;
  }
  add?.addEventListener('click', () => {
    const key = `r${next++}`;
    const holder = document.createElement('div');
    holder.innerHTML = template.innerHTML.replaceAll('Rubric[new]', `Rubric[${key}]`)
      .replaceAll('rubric-new', `rubric-${key}`).replaceAll('value="new"', `value="${key}"`);
    const row = holder.firstElementChild;
    rows.append(row);
    refresh();
    row.querySelector('input:not([type=hidden])').focus();
  });
  rows.addEventListener('click', event => {
    if (!event.target.closest('[data-rubric-remove]')) return;
    event.target.closest('[data-rubric-row]').remove();
    refresh();
    add.focus();
  });
  rows.addEventListener('input', refresh);
  // The server checks this too; stopping here keeps the files the teacher has chosen.
  editor.closest('form').addEventListener('submit', event => {
    const rest = missing();
    if (rest === 0) return;
    event.preventDefault();
    total.textContent = `The rubric must total ${required} points: ${rest > 0 ? `add ${rest} more` : `remove ${-rest}`}.`;
    total.classList.add('is-error');
    rows.querySelector('[data-rubric-points]').focus();
    total.scrollIntoView({ block: 'center' });
  });
  refresh();
})();
