(function () {
    "use strict";

    function toggleNote(id) {
        if (!id) return;
        const el = document.getElementById(id);
        const ch = document.getElementById("chevron-" + id);
        if (!el) return;
        const isHidden = el.style.display === "none";
        el.style.display = isHidden ? "block" : "none";
        if (ch) {
            ch.textContent = isHidden ? "▼" : "▶";
        }
        if (isHidden) {
            const ta = el.querySelector("textarea");
            if (ta) ta.focus();
        }
    }

    document.addEventListener("click", (e) => {
        const trigger = e.target.closest("[data-toggle-note]");
        if (!trigger) return;
        toggleNote(trigger.dataset.toggleNote);
    });

    document.addEventListener("submit", (e) => {
        const form = e.target.closest("form[data-confirm]");
        if (!form) return;
        const msg = form.dataset.confirm;
        if (msg && !window.confirm(msg)) {
            e.preventDefault();
        }
    });
})();
