const panel = document.querySelector("[data-analysis-status-url]");

function refreshWhileRunning() {
    if (panel?.querySelector("[data-analysis-state='active']")) {
        window.setTimeout(refreshAnalysisStatus, 2000);
    }
}

async function refreshAnalysisStatus() {
    try {
        const response = await fetch(panel.dataset.analysisStatusUrl, { cache: "no-store" });
        if (!response.ok || response.redirected) return;
        panel.innerHTML = await response.text();
    } catch {
        // A later poll can recover from a temporary connection failure.
    }
    refreshWhileRunning();
}

refreshWhileRunning();
