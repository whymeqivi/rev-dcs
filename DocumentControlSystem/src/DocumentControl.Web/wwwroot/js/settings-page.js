(function () {
    "use strict";

    const tabButtons = document.querySelectorAll(".settings-tab-btn");
    const tabPanes = document.querySelectorAll(".settings-tab-pane");

    function switchTab(tabId) {
        tabButtons.forEach(btn => {
            const isActive = btn.getAttribute("data-tab") === tabId;
            btn.classList.toggle("active", isActive);
        });

        tabPanes.forEach(pane => {
            const isActive = pane.id === "pane-" + tabId;
            pane.classList.toggle("active", isActive);
        });

        try {
            history.replaceState(null, "", "#" + tabId);
        } catch (e) {
            location.hash = tabId;
        }
    }

    tabButtons.forEach(btn => {
        btn.addEventListener("click", function () {
            const tabId = this.getAttribute("data-tab");
            switchTab(tabId);
        });
    });

    let initialTab = "stamp";
    const hash = window.location.hash ? window.location.hash.substring(1) : "";
    if (hash && document.getElementById("pane-" + hash)) {
        initialTab = hash;
    }

    switchTab(initialTab);

    function applyResyncStatus(status) {
        if (!status || !status.nodeId) return;
        const id = status.nodeId;
        const escapedId = CSS.escape(id);
        const box = document.querySelector(`[data-resync-box="${escapedId}"]`);
        const label = document.querySelector(`[data-resync-label="${escapedId}"]`);
        const pctEl = document.querySelector(`[data-resync-pct="${escapedId}"]`);
        const bar = document.querySelector(`[data-resync-bar="${escapedId}"]`);
        const btn = document.querySelector(`[data-resync-btn="${escapedId}"]`);

        if (!box || !label || !pctEl || !bar) return;

        const pct = typeof status.percent === "number" ? status.percent : 0;
        const processed = status.processedCount || 0;
        const total = status.totalCount || 0;

        box.style.display = "block";
        pctEl.textContent = pct.toFixed(1) + "%";
        bar.style.width = Math.max(0, Math.min(100, pct)) + "%";

        if (status.isRunning) {
            label.textContent = `Синхронизация: ${pct.toFixed(1)}% (${processed} / ${total})`;
            bar.style.background = "var(--accent-blue)";
            if (btn) {
                btn.disabled = true;
                btn.textContent = "Синхронизация...";
            }
        } else if (status.lastError) {
            label.textContent = `Ошибка синхронизации: ${status.lastError}`;
            bar.style.background = "var(--accent-red)";
            if (btn) {
                btn.disabled = false;
                btn.textContent = "Полная синхронизация (Full Resync)";
            }
        } else if (status.isCompleted) {
            label.textContent = `Синхронизация завершена: 100.0% (${processed} / ${total})`;
            bar.style.background = "var(--accent-green)";
            if (btn) {
                btn.disabled = false;
                btn.textContent = "Полная синхронизация (Full Resync)";
            }
        }
    }

    const hasResyncNodes = document.querySelector("[data-resync-node-id]") !== null;
    if (hasResyncNodes) {
        if (typeof connection !== "undefined" && connection) {
            connection.on("resyncProgress", applyResyncStatus);
        }

        async function fetchResyncStatuses() {
            try {
                const resp = await fetch("/settings?handler=ResyncStatus", { headers: { "Accept": "application/json" } });
                if (!resp.ok) return;
                const list = await resp.json();
                if (Array.isArray(list)) {
                    list.forEach(applyResyncStatus);
                }
            } catch (e) {
                // Ignore transient network errors during polling
            }
        }

        fetchResyncStatuses();
        setInterval(fetchResyncStatuses, 10000);
    }

    document.addEventListener("submit", (e) => {
        const confirmForm = e.target.closest("form[data-confirm]");
        if (!confirmForm) return;
        const msg = confirmForm.dataset.confirm;
        if (msg && !window.confirm(msg)) {
            e.preventDefault();
        }
    });

    const ownerModal = document.getElementById("ownerPasswordModal");
    const ownerModalForm = document.getElementById("ownerPasswordModalForm");
    const ownerModalInput = document.getElementById("ownerModalPasswordInput");
    const ownerModalDesc = document.getElementById("ownerModalActionDesc");
    const ownerModalCloseBtn = document.getElementById("ownerModalCloseBtn");
    const ownerModalCancelBtn = document.getElementById("ownerModalCancelBtn");
    let pendingOwnerForm = null;

    function closeOwnerModal() {
        if (!ownerModal) return;
        ownerModal.style.display = "none";
        if (ownerModalInput) ownerModalInput.value = "";
        pendingOwnerForm = null;
    }

    if (ownerModal && ownerModalForm && ownerModalInput) {
        document.querySelectorAll("form[data-owner-confirm]").forEach(form => {
            form.addEventListener("submit", function (e) {
                e.preventDefault();
                pendingOwnerForm = this;
                const desc = this.getAttribute("data-owner-confirm");
                if (ownerModalDesc && desc) {
                    ownerModalDesc.textContent = desc + ". Введите пароль Владельца (главного администратора) для подтверждения.";
                }
                ownerModalInput.value = "";
                ownerModal.style.display = "flex";
                setTimeout(() => ownerModalInput.focus(), 10);
            });
        });

        ownerModalForm.addEventListener("submit", function (e) {
            e.preventDefault();
            if (!pendingOwnerForm) {
                closeOwnerModal();
                return;
            }
            const pwd = ownerModalInput.value;
            if (!pwd) {
                ownerModalInput.focus();
                return;
            }
            const targetForm = pendingOwnerForm;
            const hiddenInput = targetForm.querySelector('input[name="ownerPassword"]');
            if (hiddenInput) {
                hiddenInput.value = pwd;
            }
            closeOwnerModal();
            targetForm.submit();
        });

        if (ownerModalCloseBtn) ownerModalCloseBtn.addEventListener("click", closeOwnerModal);
        if (ownerModalCancelBtn) ownerModalCancelBtn.addEventListener("click", closeOwnerModal);
        ownerModal.addEventListener("click", function (e) {
            if (e.target === ownerModal) closeOwnerModal();
        });
        document.addEventListener("keydown", function (e) {
            if (e.key === "Escape" && ownerModal.style.display === "flex") {
                closeOwnerModal();
            }
        });
    }
})();
