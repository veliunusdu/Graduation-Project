const panel = document.querySelector("[data-analysis-status-url]");
const notice = document.querySelector("[data-analysis-notice]");
let starting = false;

panel?.addEventListener("click", event => {
    const button = event.target.closest("[data-analysis-prefill]");
    if (!button || starting) return;

    const isGrade = button.dataset.analysisPrefill === "grade";
    const field = document.getElementById(isGrade ? "Grade" : "Feedback");
    const suggestion = isGrade ? button.dataset.suggestedGrade
        : panel.querySelector("[data-analysis-feedback]")?.textContent;
    if (isGrade && !field) {
        notice.textContent = "This assignment has a rubric. Give points for each criterion and the grade is calculated.";
        return;
    }
    if (!field || !suggestion) return;

    if (field.value !== "" || field.validity.badInput) {
        notice.textContent = `Your ${isGrade ? "grade" : "feedback"} was kept. Clear the field to use the suggestion.`;
        field.focus();
        return;
    }

    field.value = suggestion;
    field.dispatchEvent(new Event("input", { bubbles: true }));
    notice.textContent = "Suggestion copied. Edit it as needed, then save to publish your review.";
    field.focus();
});

panel?.addEventListener("submit", async event => {
    const form = event.target;
    if (!form.matches("[data-analysis-run]")) return;
    event.preventDefault();
    if (starting) return;

    const button = form.querySelector("button[type='submit']");
    const data = new FormData(form);
    data.set("renderPanel", "true");
    starting = true;
    button.disabled = true;
    notice.textContent = "";
    try {
        const response = await fetch(form.action, { method: "POST", body: data });
        if (!response.ok || response.redirected) throw new Error("Analysis could not be queued.");
        panel.innerHTML = await response.text();
        refreshWhileRunning();
    } catch {
        notice.textContent = "Could not start analysis. Try again; your review fields were kept.";
    } finally {
        starting = false;
        button.disabled = false;
    }
});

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
