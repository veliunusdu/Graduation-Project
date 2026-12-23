(() => {
  const button = document.querySelector('[data-summary-draft]');
  if (!button) return;
  const status = document.querySelector('[data-summary-status]');
  button.form.addEventListener('submit', event => {
    if (event.submitter !== button) return;
    status.textContent = 'Writing a draft. This can take up to two minutes.';
    // Disabled after the submit starts, so the request is still sent.
    setTimeout(() => { button.disabled = true; });
  });
  // Coming back with the browser's Back button restores the page as it was left.
  window.addEventListener('pageshow', event => { if (event.persisted) { button.disabled = false; status.textContent = ''; } });
})();
