/**
 * DocumentControl v2 — Frontend Application
 * 
 * Responsibilities:
 * 1. SignalR connection to receive real-time Worker events
 * 2. Toast notification system
 * 3. Form UX (loading states, validation feedback)
 * 4. Auto-dismiss alerts
 */

// ── SignalR connection ─────────────────────────────────────────────────────
const connection = new signalR.HubConnectionBuilder()
    .withUrl("/hubs/notifications")
    .withAutomaticReconnect([1000, 2000, 5000, 10000, 30000])
    .configureLogging(signalR.LogLevel.Warning)
    .build();

// Worker pushed a package status change
connection.on("packageStatusChanged", (data) => {
    const type = statusToToastType(data.status);
    const msg = data.errorMessage ? `${statusToLabel(data.status)}: ${data.errorMessage}` : statusToLabel(data.status);
    showToast(type, `Комплект «${data.name}»`, msg);
    refreshPackageRow(data);
    refreshDashboardStats();
});

// Worker pushed a version status change
connection.on("versionStatusChanged", (data) => {
    const type = data.status === 1 ? "success" : data.status === 3 ? "error" : "info";
    const msg = data.errorMessage ? `${statusToVersionLabel(data.status)}: ${data.errorMessage}` : statusToVersionLabel(data.status);
    showToast(type, `Версия #${data.formattedId}`, msg);
    refreshVersionRow(data);
    refreshDashboardStats();
});

// File monitor detected and settled a new or modified file
connection.on("fileDetected", (data) => {
    // Всплывающее уведомление отключено по запросу пользователя (только тихое живое обновление таблиц)
    insertBatchTableRow(data);
    insertMonitorTableRow(data);
});

// Worker heartbeat — update sidebar pill
connection.on("workerHeartbeat", (data) => {
    updateWorkerPill(data.isRunning);
});

// Monitor status — update sidebar pill
connection.on("monitorStatusChanged", (data) => {
    updateMonitorPill(data);
});

// Output storage status — update sidebar pill
connection.on("outputStorageStatusChanged", (data) => {
    updateOutputPill(data);
});

// Verifier nodes health changed — update sidebar dots and popover
connection.on("nodeHealthChanged", (summary) => {
    updateNodesPill(summary);
});

// System alert pushed by server (e.g. Storage offline, Worker dead with stuck queue)
connection.on("systemAlert", (alert) => {
    const severity = (alert.severity || "info").toLowerCase();
    const toastType = severity === "error" ? "error" : severity === "warning" ? "warning" : "success";
    showToast(toastType, alert.title, alert.message, severity === "error" ? 8000 : 5000);
    updateSystemBanner(alert);
});

// Reconnect events
connection.onreconnecting(() => {
    updateWorkerPill(false);
    updateMonitorPill({ status: "Connecting" });
    updateOutputPill({ status: "Connecting" });
});
connection.onreconnected(() => {
    // When reconnected, the server's OnConnectedAsync automatically sends fresh worker and storage status
    console.debug("[SignalR] Reconnected");
});
connection.onclose(() => {
    updateWorkerPill(false);
    updateMonitorPill({ status: "Disconnected" });
    updateOutputPill({ status: "Disconnected" });
});

// Start connection
async function startSignalR() {
    try {
        await connection.start();
        console.debug("[SignalR] Connected");
    } catch (err) {
        console.warn("[SignalR] Failed to connect:", err);
        updateWorkerPill(false);
        updateMonitorPill({ status: "Disconnected" });
        updateOutputPill({ status: "Disconnected" });
        setTimeout(startSignalR, 5000);
    }
}

startSignalR();

// ── System critical / warning banner ───────────────────────────────────────
function updateSystemBanner(alert) {
    const container = document.getElementById("system-alerts-container");
    if (!container) return;

    const source = alert.source || "System";
    const existing = container.querySelector(`[data-alert-source="${source}"]`);

    if (alert.severity === "Success") {
        if (existing) {
            existing.style.transition = "opacity 0.3s ease";
            existing.style.opacity = "0";
            setTimeout(() => existing.remove(), 300);
        }
        return;
    }

    const alertClass = alert.severity === "Error" ? "alert-danger" : "alert-warning";
    const icon = alert.severity === "Error"
        ? '<svg class="ui-icon ui-icon-md ui-icon-red"><use href="#icon-x-circle"/></svg>'
        : '<svg class="ui-icon ui-icon-md ui-icon-amber"><use href="#icon-alert-triangle"/></svg>';

    if (existing) {
        existing.className = `alert ${alertClass}`;
        existing.innerHTML = `
            <span class="alert-icon">${icon}</span>
            <div style="flex:1">
                <div style="font-weight:600;margin-bottom:2px">${escapeHtml(alert.title)}</div>
                <div style="font-size:13px">${escapeHtml(alert.message)}</div>
            </div>
            <button type="button" class="alert-close" onclick="this.closest('.alert').remove()">&times;</button>
        `;
    } else {
        const banner = document.createElement("div");
        banner.className = `alert ${alertClass}`;
        banner.dataset.alertSource = source;
        banner.innerHTML = `
            <span class="alert-icon">${icon}</span>
            <div style="flex:1">
                <div style="font-weight:600;margin-bottom:2px">${escapeHtml(alert.title)}</div>
                <div style="font-size:13px">${escapeHtml(alert.message)}</div>
            </div>
            <button type="button" class="alert-close" onclick="this.closest('.alert').remove()">&times;</button>
        `;
        container.appendChild(banner);
    }
}

// ── Monitor status pill ────────────────────────────────────────────────────
function updateMonitorPill(data) {
    const pill = document.getElementById("monitor-status-pill");
    if (!pill) return;
    const dot = pill.querySelector(".status-dot");
    const label = pill.querySelector(".monitor-label");

    const status = (data && data.status) ? data.status.toLowerCase() : "unknown";

    if (status === "connected") {
        pill.className = "worker-status-pill online";
        if (dot) dot.className = "status-dot pulse";
        if (label) label.textContent = "Мониторинг: активен";
        pill.title = data.watchPath ? `Мониторинг активен: ${data.watchPath}` : "Мониторинг активен";
    } else if (status === "connecting") {
        pill.className = "worker-status-pill connecting";
        if (dot) dot.className = "status-dot pulse";
        if (label) label.textContent = "Мониторинг: связь...";
        pill.title = data.watchPath ? `Подключение к хранилищу: ${data.watchPath}` : "Подключение к хранилищу...";
    } else if (status === "stopped") {
        pill.className = "worker-status-pill stopped";
        if (dot) dot.className = "status-dot";
        if (label) label.textContent = "Мониторинг: выключен";
        pill.title = "Мониторинг остановлен";
    } else {
        pill.className = "worker-status-pill offline";
        if (dot) dot.className = "status-dot";
        if (label) label.textContent = "Мониторинг: offline";
        const reason = data && (data.errorMessage || data.watchPath);
        pill.title = reason ? `Сетевое хранилище недоступно: ${reason}` : "Сетевое хранилище недоступно";
    }
}

// ── Output storage status pill ─────────────────────────────────────────────
function updateOutputPill(data) {
    const pill = document.getElementById("output-status-pill");
    if (!pill) return;
    const dot = pill.querySelector(".status-dot");
    const label = pill.querySelector(".output-label");

    if (data && data.isConfigured === false) {
        pill.className = "worker-status-pill local";
        if (dot) dot.className = "status-dot";
        if (label) label.textContent = "Выход: локальный (_output)";
        pill.title = "Путь выхода не задан в конфигурации. Готовые ревизии сохраняются в подпапку _output каждого комплекта.";
        return;
    }

    const status = (data && data.status) ? data.status.toLowerCase() : "unknown";

    if (status === "connected") {
        pill.className = "worker-status-pill online";
        if (dot) dot.className = "status-dot pulse";
        if (label) label.textContent = "Выход: активен";
        pill.title = data.outputRoot ? `Папка выхода активна: ${data.outputRoot}` : "Папка выхода активна";
    } else if (status === "connecting") {
        pill.className = "worker-status-pill connecting";
        if (dot) dot.className = "status-dot pulse";
        if (label) label.textContent = "Выход: связь...";
        pill.title = data.outputRoot ? `Подключение к папке выхода: ${data.outputRoot}` : "Подключение к папке выхода...";
    } else if (status === "stopped") {
        pill.className = "worker-status-pill stopped";
        if (dot) dot.className = "status-dot";
        if (label) label.textContent = "Выход: остановлен";
        pill.title = "Мониторинг хранилища выхода остановлен";
    } else {
        pill.className = "worker-status-pill offline";
        if (dot) dot.className = "status-dot";
        if (label) label.textContent = "Выход: offline";
        const reason = data && (data.errorMessage || data.outputRoot);
        pill.title = reason ? `Папка выхода недоступна: ${reason}` : "Папка выхода недоступна";
    }
}

// ── Worker status pill ─────────────────────────────────────────────────────
function updateWorkerPill(online) {
    const pill = document.getElementById("worker-status-pill");
    if (!pill) return;
    const dot = pill.querySelector(".status-dot");
    const label = pill.querySelector(".worker-label");

    if (online) {
        pill.className = "worker-status-pill online";
        if (dot) { dot.className = "status-dot pulse"; }
        if (label) label.textContent = "Воркер: активен";
    } else {
        pill.className = "worker-status-pill offline";
        if (dot) { dot.className = "status-dot"; }
        if (label) label.textContent = "Воркер: offline";
    }
}

// ── Verifier nodes status pill & dynamic dots ──────────────────────────────
function updateNodesPill(summary) {
    const pill = document.getElementById("nodes-status-pill");
    const dotsContainer = document.getElementById("nodes-dots-container");
    const label = document.getElementById("nodes-label");
    const counter = document.getElementById("nodes-popover-counter");
    const list = document.getElementById("nodes-popover-list");

    if (!summary) return;

    const total = summary.totalConfigured || 0;
    const active = summary.activeCount || 0;
    const online = summary.onlineCount || 0;
    const nodes = summary.nodes || [];

    // 1. Update pill container class
    if (pill) {
        if (active === 0) {
            pill.className = "worker-status-pill stopped";
        } else if (online === active) {
            pill.className = "worker-status-pill online";
        } else if (online > 0) {
            pill.className = "worker-status-pill connecting";
        } else {
            pill.className = "worker-status-pill offline";
        }
    }

    // 2. Update dots representation
    if (dotsContainer) {
        dotsContainer.innerHTML = "";
        if (active === 0) {
            dotsContainer.innerHTML = '<span class="status-dot"></span>';
        } else if (active === 1) {
            const isDotOnline = online === 1;
            dotsContainer.innerHTML = `<span class="status-dot ${isDotOnline ? "pulse dot-online" : "dot-offline"}"></span>`;
        } else if (active === 2) {
            const dot1 = nodes[0] && nodes[0].isOnline;
            const dot2 = nodes[1] && nodes[1].isOnline;
            dotsContainer.innerHTML = `
                <span class="status-dot ${dot1 ? "pulse dot-online" : "dot-offline"}"></span>
                <span class="status-dot ${dot2 ? "pulse dot-online" : "dot-offline"}"></span>
            `;
        } else {
            // 3 dots representation (proportional, failed nodes light up bright RED)
            const greenCount = online === active ? 3 : (online === 0 ? 0 : (online > active / 2.0 ? 2 : 1));
            let html = "";
            for (let d = 0; d < 3; d++) {
                if (d < greenCount) {
                    html += '<span class="status-dot pulse dot-online"></span>';
                } else {
                    html += '<span class="status-dot dot-offline"></span>';
                }
            }
            dotsContainer.innerHTML = html;
        }
    }

    // 3. Update pill text label
    if (label) {
        if (active === 0) {
            label.textContent = "Ноды: не заданы";
        } else if (active === 1) {
            label.textContent = online === 1 ? "Нода: online" : "Нода: offline";
        } else {
            label.textContent = `Ноды: ${online}/${active}`;
        }
    }

    // 4. Update popover counter
    if (counter) {
        counter.textContent = `${online} / ${active} онлайн`;
    }

    // 5. Update popover list
    if (list) {
        if (nodes.length === 0) {
            list.innerHTML = '<div class="nodes-popover-empty">Нет сконфигурированных узлов.<br />Настройте в <code>nodes.json</code>.</div>';
        } else {
            list.innerHTML = nodes.map(n => {
                const isEnabled = n.isEnabled !== false;
                const isOnline = !!n.isOnline;
                const itemClass = isEnabled ? (isOnline ? "online" : "offline") : "disabled";
                const dotClass = (isEnabled && isOnline) ? "pulse" : "";
                const latencyText = isOnline ? `${n.latencyMs} мс` : (isEnabled ? "Отказ" : "Выкл");
                const errorHtml = (!isOnline && isEnabled && n.errorMessage)
                    ? `<div class="nodes-item-error" title="${escapeHtml(n.errorMessage)}">${escapeHtml(n.errorMessage)}</div>`
                    : "";

                return `
                    <div class="nodes-popover-item ${itemClass}">
                        <div class="nodes-item-header">
                            <span class="nodes-item-dot ${dotClass}"></span>
                            <span class="nodes-item-name" title="${escapeHtml(n.id || "")}">${escapeHtml(n.name || n.id || "Узел")}</span>
                            <span class="nodes-item-latency">${latencyText}</span>
                        </div>
                        <div class="nodes-item-url">${escapeHtml(n.baseUrl || "")}</div>
                        ${errorHtml}
                    </div>
                `;
            }).join("");
        }
    }
}

// ── Toast system ───────────────────────────────────────────────────────────
const TOAST_ICONS = {
    success: '<svg class="ui-icon ui-icon-md ui-icon-green"><use href="#icon-check-circle"/></svg>',
    error: '<svg class="ui-icon ui-icon-md ui-icon-red"><use href="#icon-x-circle"/></svg>',
    warning: '<svg class="ui-icon ui-icon-md ui-icon-amber"><use href="#icon-alert-triangle"/></svg>',
    info: '<svg class="ui-icon ui-icon-md ui-icon-blue"><use href="#icon-info"/></svg>'
};

function showToast(type, title, message, durationMs = 5000) {
    const container = document.getElementById("toast-container");
    if (!container) return;

    const toast = document.createElement("div");
    toast.className = `toast toast-${type}`;
    toast.innerHTML = `
        <span class="toast-icon">${TOAST_ICONS[type] || "•"}</span>
        <div class="toast-body">
            <div class="toast-title">${escapeHtml(title)}</div>
            ${message ? `<div class="toast-msg">${escapeHtml(message)}</div>` : ""}
        </div>
    `;

    toast.addEventListener("click", () => dismissToast(toast));
    container.appendChild(toast);

    if (durationMs > 0) {
        setTimeout(() => dismissToast(toast), durationMs);
    }
}

function dismissToast(toast) {
    toast.style.animation = "slideOut 0.25s ease-in forwards";
    toast.addEventListener("animationend", () => toast.remove(), { once: true });
}

// ── Alert auto-dismiss ─────────────────────────────────────────────────────
document.querySelectorAll(".alert[data-auto-dismiss]").forEach(alert => {
    const delay = parseInt(alert.dataset.autoDismiss) || 5000;
    setTimeout(() => {
        alert.style.transition = "opacity 0.4s ease";
        alert.style.opacity = "0";
        setTimeout(() => alert.remove(), 400);
    }, delay);
});

document.querySelectorAll(".alert-close").forEach(btn => {
    btn.addEventListener("click", () => {
        const alert = btn.closest(".alert");
        if (alert) {
            alert.style.opacity = "0";
            setTimeout(() => alert.remove(), 300);
        }
    });
});

// ── Form loading states ────────────────────────────────────────────────────
document.querySelectorAll("form[data-loading]").forEach(form => {
    form.addEventListener("submit", () => {
        const btn = form.querySelector("button[type=submit]");
        if (!btn) return;
        btn.disabled = true;
        const original = btn.innerHTML;
        btn.dataset.originalHtml = original;
        btn.innerHTML = `<span class="spinner"></span> Обработка...`;
    });
});

// ── Package row refresh (partial update without full page reload) ──────────
function refreshPackageRow(data) {
    const row = document.querySelector(`[data-package-id="${data.packageId}"]`);
    if (!row) return; // row not on screen — full refresh will pick it up on next load

    const badgeEl = row.querySelector(".package-status-badge");
    if (badgeEl) {
        badgeEl.className = `badge ${statusToBadgeClass(data.status)}`;
        badgeEl.innerHTML = statusToLabelHtml(data.status);
    }

    const errorEl = row.querySelector(".package-error-msg");
    if (errorEl) {
        errorEl.textContent = data.errorMessage || "";
        errorEl.style.display = data.errorMessage ? "block" : "none";
    }
}

// ── Version row refresh (live update on /packages) ─────────────────────────
function refreshVersionRow(data) {
    const item = document.querySelector(`[data-version-id="${data.id}"]`);
    if (!item) return;

    const badgeEl = item.querySelector(".version-status-badge");
    if (badgeEl) {
        badgeEl.className = `badge ${versionStatusToBadgeClass(data.status)} version-status-badge`;
        badgeEl.innerHTML = statusToVersionLabelHtml(data.status);
    }

    const nextEl = item.nextElementSibling;
    if (nextEl && nextEl.classList.contains("version-error-msg")) {
        if (data.errorMessage) {
            nextEl.innerHTML = `<svg class="ui-icon ui-icon-sm" style="width:12px;height:12px"><use href="#icon-alert-triangle"/></svg> <span>${escapeHtml(data.errorMessage)}</span>`;
            nextEl.style.display = "flex";
        } else {
            nextEl.innerHTML = "";
            nextEl.style.display = "none";
        }
    }
}

// ── Refresh Dashboard Stats Cards ──────────────────────────────────────────
async function refreshDashboardStats() {
    const totalPkgEl = document.getElementById("stat-total-packages");
    if (!totalPkgEl) return; // Not on /dashboard

    try {
        const resp = await fetch("/dashboard?handler=Stats");
        if (!resp.ok) return;
        const stats = await resp.json();

        const updateVal = (id, val) => {
            const el = document.getElementById(id);
            if (el && val !== undefined) el.textContent = val;
        };

        updateVal("stat-total-packages", stats.totalPackages);
        updateVal("stat-active-packages", stats.activePackages);
        updateVal("stat-queue-packages", stats.inQueuePackages);
        updateVal("stat-error-packages", stats.errorPackages);
        updateVal("stat-total-versions", stats.totalVersions);
        updateVal("stat-processing-versions", stats.processingVersions);
    } catch {
        // Ignore background stats fetch errors
    }
}

// ── Real-time File Monitor Dynamic Inserts ─────────────────────────────────
function insertBatchTableRow(data) {
    const table = document.getElementById("batch-table");
    if (!table) return;

    const tbody = table.querySelector("tbody");
    if (!tbody) return;

    const emptyState = document.querySelector("#batch-panel .empty-state");
    if (emptyState) {
        location.reload();
        return;
    }

    const isPdf = data.fullPath.toLowerCase().endsWith(".pdf");
    const isDeleted = data.changeType === "Deleted";
    const isActionable = !isDeleted;

    const tr = document.createElement("tr");
    tr.className = `batch-row monitor-row ${isActionable ? "" : "batch-row-muted"} row-highlight-new`;
    if (!isActionable) tr.style.opacity = ".45";
    tr.dataset.eventType = data.changeType;
    tr.dataset.eventTime = data.detectedAt;
    tr.dataset.eventPath = data.fullPath;
    if (data.oldFullPath) tr.dataset.eventOldpath = data.oldFullPath;

    const badgeClass = evtBadgeClass(data.changeType);

    tr.innerHTML = `
        <td style="text-align:center">
            ${isActionable ? `<input type="checkbox" class="batch-checkbox" style="cursor:pointer" data-path="${escapeHtml(data.fullPath)}" data-default-action="${isPdf ? '1' : '0'}">` : ''}
        </td>
        <td class="text-muted text-sm" style="white-space:nowrap">${escapeHtml(data.timeFormatted)}</td>
        <td><span class="badge ${badgeClass}">${escapeHtml(data.changeType)}</span></td>
        <td class="text-sm" style="word-break:break-all">
            <span class="path-text">${escapeHtml(data.fullPath)}</span>
            ${data.oldFullPath ? `<div style="font-size:12px;margin-top:4px;color:var(--text-secondary)">← <span class="path-text">${escapeHtml(data.oldFullPath)}</span></div>` : ''}
        </td>
        <td>
            ${isActionable ? `
                <select class="batch-action-select form-control" style="padding:4px 6px;font-size:12px;height:auto" disabled>
                    <option value="0"${isPdf ? '' : ' selected'}>Зарег. комплект</option>
                    <option value="1"${isPdf ? ' selected' : ''}>Добавить версию</option>
                </select>
            ` : '<span class="text-muted text-sm">—</span>'}
        </td>
    `;

    tbody.insertBefore(tr, tbody.firstChild);

    while (tbody.children.length > 100) {
        tbody.removeChild(tbody.lastElementChild);
    }

    if (typeof window.updateBatchUI === "function") {
        window.updateBatchUI();
    }
}

function insertMonitorTableRow(data) {
    const table = document.getElementById("monitor-events-table");
    if (!table) return;

    const tbody = table.querySelector("tbody");
    if (!tbody) return;

    const emptyState = document.querySelector(".card > .empty-state");
    if (emptyState) {
        location.reload();
        return;
    }

    const tr = document.createElement("tr");
    tr.className = "monitor-row row-highlight-new";
    tr.dataset.eventType = data.changeType;
    tr.dataset.eventTime = data.detectedAt;
    tr.dataset.eventPath = data.fullPath;
    if (data.oldFullPath) tr.dataset.eventOldpath = data.oldFullPath;

    const badgeClass = evtBadgeClass(data.changeType);

    tr.innerHTML = `
        <td class="text-muted text-sm">${escapeHtml(data.timeFormatted)}</td>
        <td><span class="badge ${badgeClass}">${escapeHtml(data.changeType)}</span></td>
        <td>
            <span class="path-text">${escapeHtml(data.fullPath)}</span>
            ${data.oldFullPath ? `<div style="font-size:12px;margin-top:4px;color:var(--text-secondary)">← <span class="path-text">${escapeHtml(data.oldFullPath)}</span></div>` : ''}
        </td>
    `;

    tbody.insertBefore(tr, tbody.firstChild);

    while (tbody.children.length > 100) {
        tbody.removeChild(tbody.lastElementChild);
    }
}

function versionStatusToBadgeClass(status) {
    const classes = { 0: "badge-yellow", 1: "badge-green", 2: "badge-gray", 3: "badge-red", 4: "badge-red" };
    return classes[status] ?? "badge-gray";
}

function evtBadgeClass(type) {
    switch (type) {
        case "Created": return "badge-green";
        case "Deleted": return "badge-red";
        case "Renamed": return "badge-blue";
        default: return "badge-yellow";
    }
}

// ── Helpers ────────────────────────────────────────────────────────────────
function statusToLabelHtml(status) {
    if (status === 0) return 'В очереди';
    const labels = { 1: "Зарегистрирован", 2: "Активен", 3: "Архив", 4: "Ошибка" };
    return labels[status] ?? "Неизвестно";
}
function statusToVersionLabelHtml(status) {
    if (status === 0) return '<span class="badge-spinner"></span> Обработка';
    const labels = { 1: "Готова", 2: "Устарела", 3: "Ошибка", 4: '<svg class="ui-icon ui-icon-sm"><use href="#icon-ban"/></svg> Отозвана' };
    return labels[status] ?? "Неизвестно";
}
function statusToLabel(status) {
    const labels = { 0: "В очереди", 1: "Зарегистрирован", 2: "Активен", 3: "Архив", 4: "Ошибка" };
    return labels[status] ?? "Неизвестно";
}
function statusToVersionLabel(status) {
    const labels = { 0: "В обработке", 1: "Готова", 2: "Устарела", 3: "Ошибка обработки", 4: "Отозвана из производства" };
    return labels[status] ?? "Неизвестно";
}
function statusToToastType(status) {
    if (status === 2) return "success"; // Active
    if (status === 4) return "error";   // Error
    if (status === 1) return "info";    // Registered
    return "info";
}
function statusToBadgeClass(status) {
    const classes = { 0: "badge-yellow", 1: "badge-blue", 2: "badge-green", 3: "badge-gray", 4: "badge-red" };
    return classes[status] ?? "badge-gray";
}
function escapeHtml(str) {
    const div = document.createElement("div");
    div.appendChild(document.createTextNode(String(str)));
    return div.innerHTML;
}

// ── Theme Switcher (Cookie-based, persistent across reboots) ───────────────
function initThemeToggle() {
    const btn = document.getElementById("theme-toggle-btn");
    if (!btn) return;

    btn.addEventListener("click", () => {
        const root = document.documentElement;
        const currentTheme = root.getAttribute("data-theme") || "dark";
        const nextTheme = currentTheme === "dark" ? "light" : "dark";
        
        root.setAttribute("data-theme", nextTheme);
        document.cookie = `doccontrol_theme=${nextTheme}; path=/; max-age=31536000; SameSite=Lax`;
    });
}

if (document.readyState === "loading") {
    document.addEventListener("DOMContentLoaded", initThemeToggle);
} else {
    initThemeToggle();
}
