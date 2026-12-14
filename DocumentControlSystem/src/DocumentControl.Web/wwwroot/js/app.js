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
    let existing = null;
    for (const child of container.children) {
        if (child.dataset && child.dataset.alertSource === source) {
            existing = child;
            break;
        }
    }

    if (alert.severity === "Success") {
        if (existing) {
            existing.style.transition = "opacity 0.3s ease";
            existing.style.opacity = "0";
            setTimeout(() => existing.remove(), 300);
        }
        return;
    }

    const alertClass = alert.severity === "Error" ? "alert-danger" : "alert-warning";
    const iconId = alert.severity === "Error" ? "icon-x-circle" : "icon-alert-triangle";
    const iconColorClass = alert.severity === "Error" ? "ui-icon-red" : "ui-icon-amber";

    const banner = existing || document.createElement("div");
    banner.className = `alert ${alertClass}`;
    banner.dataset.alertSource = source;

    const iconWrap = document.createElement("span");
    iconWrap.className = "alert-icon";
    iconWrap.appendChild(createSvgIcon(iconId, `ui-icon ui-icon-md ${iconColorClass}`));

    const bodyWrap = document.createElement("div");
    bodyWrap.style.flex = "1";

    const titleEl = document.createElement("div");
    titleEl.style.fontWeight = "600";
    titleEl.style.marginBottom = "2px";
    titleEl.textContent = alert.title ?? "";

    const msgEl = document.createElement("div");
    msgEl.style.fontSize = "13px";
    msgEl.textContent = alert.message ?? "";

    bodyWrap.appendChild(titleEl);
    bodyWrap.appendChild(msgEl);

    const closeBtn = document.createElement("button");
    closeBtn.type = "button";
    closeBtn.className = "alert-close";
    closeBtn.textContent = "×";
    closeBtn.addEventListener("click", () => banner.remove());

    banner.replaceChildren(iconWrap, bodyWrap, closeBtn);
    if (!existing) {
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
        if (dot) dot.className = "status-dot";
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
        if (dot) dot.className = "status-dot";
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
        const dotNodes = [];
        const makeDot = (cls) => {
            const dot = document.createElement("span");
            dot.className = cls;
            return dot;
        };

        if (active === 0) {
            dotNodes.push(makeDot("status-dot"));
        } else if (active === 1) {
            const isDotOnline = online === 1;
            dotNodes.push(makeDot(`status-dot ${isDotOnline ? "pulse dot-online" : "dot-offline"}`));
        } else if (active === 2) {
            const dot1 = !!(nodes[0] && nodes[0].isOnline);
            const dot2 = !!(nodes[1] && nodes[1].isOnline);
            dotNodes.push(makeDot(`status-dot ${dot1 ? "pulse dot-online" : "dot-offline"}`));
            dotNodes.push(makeDot(`status-dot ${dot2 ? "pulse dot-online" : "dot-offline"}`));
        } else {
            // 3 dots representation (proportional, failed nodes light up bright RED)
            const greenCount = online === active ? 3 : (online === 0 ? 0 : (online > active / 2.0 ? 2 : 1));
            for (let d = 0; d < 3; d++) {
                dotNodes.push(makeDot(d < greenCount ? "status-dot pulse dot-online" : "status-dot dot-offline"));
            }
        }
        dotsContainer.replaceChildren(...dotNodes);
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

    // 5. Update popover list (supports both Admin NodeHealthItem and redacted NonAdmin { nodeName, isOnline })
    if (list) {
        if (nodes.length === 0) {
            const empty = document.createElement("div");
            empty.className = "nodes-popover-empty";
            empty.textContent = "Нет сконфигурированных узлов.";
            list.replaceChildren(empty);
        } else {
            const itemEls = nodes.map(n => {
                const isRedacted = n.id === undefined && n.baseUrl === undefined && n.latencyMs === undefined && n.nodeName !== undefined;
                const isEnabled = n.isEnabled !== false;
                const isOnline = !!n.isOnline;
                const itemClass = isEnabled ? (isOnline ? "online" : "offline") : "disabled";

                const item = document.createElement("div");
                item.className = `nodes-popover-item ${itemClass}`;

                const header = document.createElement("div");
                header.className = "nodes-item-header";

                const dot = document.createElement("span");
                dot.className = (isEnabled && isOnline) ? "nodes-item-dot pulse" : "nodes-item-dot";

                const nameEl = document.createElement("span");
                nameEl.className = "nodes-item-name";
                const displayName = n.name || n.nodeName || n.id || "Узел";
                nameEl.textContent = displayName;
                if (n.id) {
                    nameEl.title = n.id;
                }

                const latencyEl = document.createElement("span");
                latencyEl.className = "nodes-item-latency";
                if (isRedacted) {
                    latencyEl.textContent = isOnline ? "Онлайн" : "Офлайн";
                } else {
                    latencyEl.textContent = isOnline ? `${n.latencyMs ?? 0} мс` : (isEnabled ? "Отказ" : "Выкл");
                }

                header.appendChild(dot);
                header.appendChild(nameEl);
                header.appendChild(latencyEl);
                item.appendChild(header);

                if (n.baseUrl) {
                    const urlEl = document.createElement("div");
                    urlEl.className = "nodes-item-url";
                    urlEl.textContent = n.baseUrl;
                    item.appendChild(urlEl);
                }

                if (!isRedacted && !isOnline && isEnabled) {
                    const diagTip = n.diagnosticHint || n.errorMessage || "";
                    if (diagTip) {
                        item.title = diagTip;
                    }
                    if (n.errorMessage) {
                        const errEl = document.createElement("div");
                        errEl.className = "nodes-item-error";
                        errEl.title = diagTip;
                        errEl.textContent = n.errorMessage;
                        item.appendChild(errEl);
                    }
                }

                return item;
            });
            list.replaceChildren(...itemEls);
        }
    }
}

// ── Toast system ───────────────────────────────────────────────────────────
const TOAST_ICON_SPECS = {
    success: { id: "icon-check-circle", cls: "ui-icon ui-icon-md ui-icon-green" },
    error: { id: "icon-x-circle", cls: "ui-icon ui-icon-md ui-icon-red" },
    warning: { id: "icon-alert-triangle", cls: "ui-icon ui-icon-md ui-icon-amber" },
    info: { id: "icon-info", cls: "ui-icon ui-icon-md ui-icon-blue" }
};

function showToast(type, title, message, durationMs = 5000) {
    const container = document.getElementById("toast-container");
    if (!container) return;

    const toast = document.createElement("div");
    toast.className = `toast toast-${type}`;

    const iconSpan = document.createElement("span");
    iconSpan.className = "toast-icon";
    const spec = TOAST_ICON_SPECS[type];
    if (spec) {
        iconSpan.appendChild(createSvgIcon(spec.id, spec.cls));
    } else {
        iconSpan.textContent = "•";
    }

    const body = document.createElement("div");
    body.className = "toast-body";

    const titleEl = document.createElement("div");
    titleEl.className = "toast-title";
    titleEl.textContent = title ?? "";
    body.appendChild(titleEl);

    if (message) {
        const msgEl = document.createElement("div");
        msgEl.className = "toast-msg";
        msgEl.textContent = message;
        body.appendChild(msgEl);
    }

    toast.appendChild(iconSpan);
    toast.appendChild(body);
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
        const spinner = document.createElement("span");
        spinner.className = "spinner";
        btn.replaceChildren(spinner, document.createTextNode(" Обработка..."));
    });
});

// ── Package row refresh (partial update without full page reload) ──────────
function refreshPackageRow(data) {
    const row = document.querySelector(`[data-package-id="${CSS.escape(String(data.packageId ?? ""))}"]`);
    if (!row) return; // row not on screen — full refresh will pick it up on next load

    const badgeEl = row.querySelector(".package-status-badge");
    if (badgeEl) {
        badgeEl.className = `badge ${statusToBadgeClass(data.status)}`;
        badgeEl.textContent = statusToLabel(data.status);
    }

    const errorEl = row.querySelector(".package-error-msg");
    if (errorEl) {
        errorEl.textContent = data.errorMessage || "";
        errorEl.style.display = data.errorMessage ? "block" : "none";
    }
}

// ── Version row refresh (live update on /packages) ─────────────────────────
function refreshVersionRow(data) {
    const item = document.querySelector(`[data-version-id="${CSS.escape(String(data.id ?? ""))}"]`);
    if (!item) return;

    const badgeEl = item.querySelector(".version-status-badge");
    if (badgeEl) {
        badgeEl.className = `badge ${versionStatusToBadgeClass(data.status)} version-status-badge`;
        renderVersionBadgeContent(badgeEl, data.status);
    }

    const nextEl = item.nextElementSibling;
    if (nextEl && nextEl.classList.contains("version-error-msg")) {
        if (data.errorMessage) {
            const icon = createSvgIcon("icon-alert-triangle", "ui-icon ui-icon-sm");
            icon.style.width = "12px";
            icon.style.height = "12px";
            const msgSpan = document.createElement("span");
            msgSpan.textContent = data.errorMessage;
            nextEl.replaceChildren(icon, document.createTextNode(" "), msgSpan);
            nextEl.style.display = "flex";
        } else {
            nextEl.replaceChildren();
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
function buildPathCell(fullPath, oldFullPath, wordBreak) {
    const td = document.createElement("td");
    if (wordBreak) {
        td.className = "text-sm";
        td.style.wordBreak = "break-all";
    }

    const pathSpan = document.createElement("span");
    pathSpan.className = "path-text";
    pathSpan.textContent = fullPath || "";
    td.appendChild(pathSpan);

    if (oldFullPath) {
        const oldDiv = document.createElement("div");
        oldDiv.style.fontSize = "12px";
        oldDiv.style.marginTop = "4px";
        oldDiv.style.color = "var(--text-secondary)";
        oldDiv.appendChild(document.createTextNode("← "));
        const oldSpan = document.createElement("span");
        oldSpan.className = "path-text";
        oldSpan.textContent = oldFullPath;
        oldDiv.appendChild(oldSpan);
        td.appendChild(oldDiv);
    }

    return td;
}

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

    const fullPath = String(data.fullPath ?? "");
    const isPdf = fullPath.toLowerCase().endsWith(".pdf");
    const isDeleted = data.changeType === "Deleted";
    const isActionable = !isDeleted;

    const tr = document.createElement("tr");
    tr.className = `batch-row monitor-row ${isActionable ? "" : "batch-row-muted"} row-highlight-new`;
    if (!isActionable) tr.style.opacity = ".45";
    tr.dataset.eventType = data.changeType ?? "";
    tr.dataset.eventTime = String(data.detectedAt ?? "");
    tr.dataset.eventPath = fullPath;
    if (data.oldFullPath) tr.dataset.eventOldpath = data.oldFullPath;

    const checkTd = document.createElement("td");
    checkTd.style.textAlign = "center";
    if (isActionable) {
        const cb = document.createElement("input");
        cb.type = "checkbox";
        cb.className = "batch-checkbox";
        cb.style.cursor = "pointer";
        cb.dataset.path = fullPath;
        cb.dataset.defaultAction = isPdf ? "1" : "0";
        checkTd.appendChild(cb);
    }
    tr.appendChild(checkTd);

    const timeTd = document.createElement("td");
    timeTd.className = "text-muted text-sm";
    timeTd.style.whiteSpace = "nowrap";
    timeTd.textContent = data.timeFormatted ?? "";
    tr.appendChild(timeTd);

    const typeTd = document.createElement("td");
    const badge = document.createElement("span");
    badge.className = `badge ${evtBadgeClass(data.changeType)}`;
    badge.textContent = data.changeType ?? "";
    typeTd.appendChild(badge);
    tr.appendChild(typeTd);

    tr.appendChild(buildPathCell(fullPath, data.oldFullPath, true));

    const actionTd = document.createElement("td");
    if (isActionable) {
        const sel = document.createElement("select");
        sel.className = "batch-action-select form-control";
        sel.style.padding = "4px 6px";
        sel.style.fontSize = "12px";
        sel.style.height = "auto";
        sel.disabled = true;

        const optPkg = document.createElement("option");
        optPkg.value = "0";
        optPkg.textContent = "Зарег. комплект";
        if (!isPdf) optPkg.selected = true;

        const optVer = document.createElement("option");
        optVer.value = "1";
        optVer.textContent = "Добавить версию";
        if (isPdf) optVer.selected = true;

        sel.appendChild(optPkg);
        sel.appendChild(optVer);
        actionTd.appendChild(sel);
    } else {
        const dash = document.createElement("span");
        dash.className = "text-muted text-sm";
        dash.textContent = "—";
        actionTd.appendChild(dash);
    }
    tr.appendChild(actionTd);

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

    const fullPath = String(data.fullPath ?? "");
    const tr = document.createElement("tr");
    tr.className = "monitor-row row-highlight-new";
    tr.dataset.eventType = data.changeType ?? "";
    tr.dataset.eventTime = String(data.detectedAt ?? "");
    tr.dataset.eventPath = fullPath;
    if (data.oldFullPath) tr.dataset.eventOldpath = data.oldFullPath;

    const timeTd = document.createElement("td");
    timeTd.className = "text-muted text-sm";
    timeTd.textContent = data.timeFormatted ?? "";
    tr.appendChild(timeTd);

    const typeTd = document.createElement("td");
    const badge = document.createElement("span");
    badge.className = `badge ${evtBadgeClass(data.changeType)}`;
    badge.textContent = data.changeType ?? "";
    typeTd.appendChild(badge);
    tr.appendChild(typeTd);

    tr.appendChild(buildPathCell(fullPath, data.oldFullPath, false));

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

function createSvgIcon(iconId, className) {
    const svgNS = "http://www.w3.org/2000/svg";
    const svg = document.createElementNS(svgNS, "svg");
    if (className) svg.setAttribute("class", className);
    const use = document.createElementNS(svgNS, "use");
    use.setAttribute("href", `#${iconId}`);
    svg.appendChild(use);
    return svg;
}

function renderVersionBadgeContent(badgeEl, status) {
    if (status === 0) {
        const spinner = document.createElement("span");
        spinner.className = "badge-spinner";
        badgeEl.replaceChildren(spinner, document.createTextNode(" Обработка"));
        return;
    }
    if (status === 4) {
        const icon = createSvgIcon("icon-ban", "ui-icon ui-icon-sm");
        badgeEl.replaceChildren(icon, document.createTextNode(" Отозвана"));
        return;
    }
    const labels = { 1: "Готова", 2: "Устарела", 3: "Ошибка" };
    badgeEl.textContent = labels[status] ?? "Неизвестно";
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
    return String(str ?? "")
        .replace(/&/g, "&amp;")
        .replace(/</g, "&lt;")
        .replace(/>/g, "&gt;")
        .replace(/"/g, "&quot;")
        .replace(/'/g, "&#39;")
        .replace(/`/g, "&#96;");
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

function initAdminReleaseNoticeBanner() {
    const form = document.getElementById("admin-release-notice-form");
    const banner = document.getElementById("admin-release-notice-banner");
    if (!form || !banner) return;

    let dismissing = false;
    const dismissBanner = async () => {
        if (dismissing) return;
        dismissing = true;
        const btn = document.getElementById("admin-release-notice-ack-btn");
        if (btn) btn.disabled = true;

        try {
            const tokenInput = form.querySelector('input[name="__RequestVerificationToken"]');
            const headers = { "Accept": "application/json" };
            if (tokenInput && tokenInput.value) {
                headers["RequestVerificationToken"] = tokenInput.value;
            }

            const resp = await fetch(form.action, {
                method: "POST",
                headers
            });

            if (resp.ok) {
                banner.remove();
            } else {
                dismissing = false;
                if (btn) btn.disabled = false;
            }
        } catch (err) {
            dismissing = false;
            if (btn) btn.disabled = false;
        }
    };

    form.addEventListener("submit", (e) => {
        e.preventDefault();
        dismissBanner();
    });

    banner.addEventListener("click", (e) => {
        if (e.target && e.target.closest("#admin-release-notice-form")) return;
        const selection = window.getSelection ? window.getSelection().toString() : "";
        if (selection) return;
        dismissBanner();
    });
}

function initLayoutUi() {
    initThemeToggle();
    initAdminReleaseNoticeBanner();
}

if (document.readyState === "loading") {
    document.addEventListener("DOMContentLoaded", initLayoutUi);
} else {
    initLayoutUi();
}
