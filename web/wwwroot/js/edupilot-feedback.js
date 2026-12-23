(() => {
  const button = document.getElementById('save-review');
  if (!button) return;
  const fields = [...button.form.querySelectorAll('input:not([type=hidden]), textarea')];
  const value = field => field.tagName === 'TEXTAREA' ? field.value.trim() : field.value;
  const persisted = button.dataset.saved === 'true';
  const original = fields.map(value);
  const scores = fields.filter(field => field.matches('[data-rubric-score]'));
  const total = document.querySelector('[data-rubric-grade]');
  function refresh() {
    const saved = persisted && fields.every((field, index) => value(field) === original[index]);
    button.textContent = saved ? 'Saved' : 'Save grade and feedback';
    button.classList.toggle('ep-button-saved', saved);
    button.classList.toggle('btn-primary', !saved);
    button.dataset.saved = String(saved);
    if (!total) return;
    if (scores.some(field => field.value === '' || !field.validity.valid)) { total.textContent = '—'; return; }
    const sum = key => scores.reduce((result, field) => result + Number(key(field)), 0);
    // Same rounding as the server: halves go up.
    total.textContent = Math.floor((200 * sum(field => field.value) + sum(field => field.max)) / (2 * sum(field => field.max)));
  }
  fields.forEach(field => field.addEventListener('input', refresh));
  if (total) refresh();
})();
