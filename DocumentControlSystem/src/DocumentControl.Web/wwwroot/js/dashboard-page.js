(function () {
    "use strict";

    const selectAll = document.getElementById("batch-select-all");
    const previewBtn = document.getElementById("batch-preview-btn");
    const resetBtn = document.getElementById("batch-reset-btn");
    const countLabel = document.getElementById("batch-selected-count");
    const overlay = document.getElementById("batch-modal-overlay");
    const modalBody = document.getElementById("batch-modal-body");
    const modalSummary = document.getElementById("batch-modal-summary");
    const modalCancel = document.getElementById("batch-modal-cancel");
    const modalAccept = document.getElementById("batch-modal-accept");
    const resultOverlay = document.getElementById("batch-result-overlay");
    const resultTitle = document.getElementById("batch-result-title");
    const resultBody = document.getElementById("batch-result-body");
    const resultClose = document.getElementById("batch-result-close");

    function makeSvgIcon(iconId, className, styleColor) {
        const svgNS = "http://www.w3.org/2000/svg";
        const svg = document.createElementNS(svgNS, "svg");
        if (className) svg.setAttribute("class", className);
        if (styleColor) svg.style.color = styleColor;
        const use = document.createElementNS(svgNS, "use");
        use.setAttribute("href", `#${iconId}`);
        svg.appendChild(use);
        return svg;
    }

    if (typeof MonitorEventFilter === "function") {
        new MonitorEventFilter({
            tableId: "batch-table",
            triggerBtnId: "dashboard-filter-btn",
            popupId: "dashboard-filter-popup",
            badgeId: "dashboard-filter-badge",
            onFilterApplied: () => {
                if (typeof updateUI === "function") {
                    updateUI();
                }
            }
        });
    }

    if (!previewBtn) return;

    let currentPreviewItems = [];

    function getAntiforgeryToken() {
        const el = document.querySelector('input[name="__RequestVerificationToken"]');
        return el ? el.value : "";
    }

    function getAllCheckboxes() {
        return Array.from(document.querySelectorAll(".batch-checkbox"));
    }

    function getAllCheckedBoxes() {
        return getAllCheckboxes().filter(cb => cb.checked);
    }

    function getVisibleCheckboxes() {
        return Array.from(document.querySelectorAll('tr.batch-row:not([style*="display: none"]) .batch-checkbox'));
    }

    function getVisibleCheckedBoxes() {
        return getVisibleCheckboxes().filter(cb => cb.checked);
    }

    function updateUI() {
        const allChecked = getAllCheckedBoxes();
        const allTotal = getAllCheckboxes().length;
        const visibleChecked = getVisibleCheckedBoxes();
        const visibleTotal = getVisibleCheckboxes().length;

        if (visibleTotal < allTotal) {
            countLabel.textContent = `Выбрано: ${allChecked.length} (в фильтре: ${visibleChecked.length} из ${visibleTotal})`;
        } else {
            countLabel.textContent = `Выбрано: ${allChecked.length} из ${allTotal}`;
        }

        previewBtn.disabled = allChecked.length === 0;
        if (selectAll) {
            selectAll.indeterminate = visibleChecked.length > 0 && visibleChecked.length < visibleTotal;
            selectAll.checked = visibleTotal > 0 && visibleChecked.length === visibleTotal;
        }
    }

    function enableSelectForRow(cb, enable) {
        const row = cb.closest("tr");
        const select = row ? row.querySelector(".batch-action-select") : null;
        if (select) select.disabled = !enable;
    }

    window.updateBatchUI = updateUI;

    const batchTableEl = document.getElementById("batch-table");
    if (batchTableEl) {
        batchTableEl.addEventListener("change", (e) => {
            const cb = e.target.closest(".batch-checkbox");
            if (!cb) return;

            enableSelectForRow(cb, cb.checked);
            if (cb.checked) {
                const row = cb.closest("tr");
                const select = row ? row.querySelector(".batch-action-select") : null;
                if (select && select.value === "") {
                    select.value = cb.dataset.defaultAction || "0";
                }
            }
            updateUI();
        });
    }

    if (selectAll) {
        selectAll.addEventListener("change", () => {
            getVisibleCheckboxes().forEach(cb => {
                cb.checked = selectAll.checked;
                enableSelectForRow(cb, cb.checked);
            });
            updateUI();
        });
    }

    if (resetBtn) {
        resetBtn.addEventListener("click", () => {
            getAllCheckboxes().forEach(cb => {
                cb.checked = false;
                enableSelectForRow(cb, false);
            });
            if (selectAll) selectAll.checked = false;
            updateUI();
        });
    }

    function collectSelectedItems() {
        return getAllCheckedBoxes().map(cb => {
            const row = cb.closest("tr");
            const select = row ? row.querySelector(".batch-action-select") : null;
            return {
                fullPath: cb.dataset.path,
                action: select ? parseInt(select.value, 10) : 0
            };
        });
    }

    async function postJson(handler, body) {
        const resp = await fetch(`/dashboard?handler=${handler}`, {
            method: "POST",
            headers: {
                "Content-Type": "application/json",
                "RequestVerificationToken": getAntiforgeryToken()
            },
            body: JSON.stringify(body)
        });
        if (!resp.ok) {
            const err = await resp.json().catch(() => ({ error: resp.statusText }));
            throw new Error(err.error || `HTTP ${resp.status}`);
        }
        return resp.json();
    }

    function createSummaryStat(iconId, color, prefixText, count) {
        const span = document.createElement("span");
        span.style.cssText = `color:${color};display:inline-flex;align-items:center;gap:5px`;
        span.appendChild(makeSvgIcon(iconId, "ui-icon ui-icon-sm"));
        span.appendChild(document.createTextNode(" " + prefixText + " "));
        const strong = document.createElement("strong");
        strong.textContent = String(count ?? 0);
        span.appendChild(strong);
        return span;
    }

    function renderPreview(data) {
        currentPreviewItems = [];
        (data.groups || []).forEach(g => (g.items || []).forEach(it => {
            if (it.status !== 2) {
                currentPreviewItems.push({ fullPath: it.fullPath, action: it.action });
            }
        }));

        if (!data.groups || data.groups.length === 0) {
            const empty = document.createElement("div");
            empty.className = "text-muted text-sm";
            empty.style.cssText = "text-align:center;padding:24px";
            empty.textContent = "Нет элементов для отображения.";
            modalBody.replaceChildren(empty);
        } else {
            const groupNodes = data.groups.map(group => {
                const card = document.createElement("div");
                card.style.cssText = "margin-bottom:18px;background:rgba(255,255,255,.02);border:1px solid rgba(255,255,255,.07);border-radius:8px;padding:12px 14px";

                const header = document.createElement("div");
                header.style.cssText = "font-weight:600;font-size:14px;margin-bottom:6px;display:flex;align-items:center;gap:8px";
                header.appendChild(makeSvgIcon("icon-package", "ui-icon ui-icon-md ui-icon-blue"));
                const titleSpan = document.createElement("span");
                titleSpan.style.wordBreak = "break-all";
                titleSpan.appendChild(document.createTextNode("Комплект: "));
                const titleStrong = document.createElement("strong");
                titleStrong.textContent = group.groupLabel ?? "";
                titleSpan.appendChild(titleStrong);
                header.appendChild(titleSpan);
                card.appendChild(header);

                const pathDiv = document.createElement("div");
                pathDiv.style.cssText = "font-family:monospace;font-size:11px;color:var(--text-muted,#94a3b8);margin-bottom:8px;padding-left:24px;word-break:break-all";
                pathDiv.textContent = group.groupPath ?? "";
                card.appendChild(pathDiv);

                const listDiv = document.createElement("div");
                listDiv.style.cssText = "padding-left:14px;position:relative";

                (group.items || []).forEach(item => {
                    const iconId = item.status === 0 ? "icon-check-circle" : item.status === 1 ? "icon-alert-triangle" : "icon-x-circle";
                    const color = item.status === 0 ? "var(--accent-green,#22c55e)"
                        : item.status === 1 ? "var(--accent-yellow,#eab308)"
                            : "var(--accent-red,#ef4444)";
                    const bgBadge = item.status === 0 ? "rgba(34,197,94,0.14)"
                        : item.status === 1 ? "rgba(234,179,8,0.14)"
                            : "rgba(239,68,68,0.14)";
                    const borderBadge = item.status === 0 ? "rgba(34,197,94,0.35)"
                        : item.status === 1 ? "rgba(234,179,8,0.35)"
                            : "rgba(239,68,68,0.35)";
                    const actionLabel = item.action === 0 ? "Комплект" : "Версия";

                    const rowDiv = document.createElement("div");
                    rowDiv.style.cssText = "display:flex;gap:10px;padding:8px 0;border-top:1px solid rgba(255,255,255,.05);align-items:flex-start";

                    const branch = document.createElement("span");
                    branch.style.cssText = "color:var(--text-muted,#94a3b8);font-family:monospace;font-size:12px;user-select:none;margin-top:2px";
                    branch.textContent = "└──";

                    const iconWrap = document.createElement("span");
                    iconWrap.style.cssText = "flex-shrink:0;margin-top:1px";
                    iconWrap.appendChild(makeSvgIcon(iconId, "ui-icon ui-icon-sm", color));

                    const body = document.createElement("div");
                    body.style.flexGrow = "1";

                    const topLine = document.createElement("div");
                    topLine.style.cssText = "display:flex;align-items:center;gap:8px;flex-wrap:wrap";

                    const actionBadge = document.createElement("span");
                    actionBadge.style.cssText = `display:inline-block;padding:2px 8px;font-size:11px;font-weight:700;border-radius:4px;color:${color};background:${bgBadge};border:1px solid ${borderBadge};letter-spacing:0.3px`;
                    actionBadge.textContent = actionLabel;

                    const msgSpan = document.createElement("span");
                    msgSpan.className = "text-sm";
                    msgSpan.style.fontWeight = "600";
                    msgSpan.style.color = color;
                    msgSpan.textContent = item.message ?? "";

                    topLine.appendChild(actionBadge);
                    topLine.appendChild(msgSpan);

                    const itemPathDiv = document.createElement("div");
                    itemPathDiv.style.cssText = "font-size:11px;color:var(--text-muted,#94a3b8);margin-top:3px;word-break:break-all;font-family:monospace";
                    itemPathDiv.textContent = item.fullPath ?? "";

                    body.appendChild(topLine);
                    body.appendChild(itemPathDiv);

                    rowDiv.appendChild(branch);
                    rowDiv.appendChild(iconWrap);
                    rowDiv.appendChild(body);
                    listDiv.appendChild(rowDiv);
                });

                card.appendChild(listDiv);
                return card;
            });
            modalBody.replaceChildren(...groupNodes);
        }

        const summaryRow = document.createElement("div");
        summaryRow.style.cssText = "display:flex;gap:20px;font-size:13px;flex-wrap:wrap";
        summaryRow.appendChild(createSummaryStat("icon-check-circle", "var(--accent-green,#22c55e)", "Будет выполнено:", data.willSucceedCount));
        summaryRow.appendChild(createSummaryStat("icon-alert-triangle", "var(--accent-yellow,#eab308)", "Предупреждений:", data.warningCount));
        summaryRow.appendChild(createSummaryStat("icon-x-circle", "var(--accent-red,#ef4444)", "Ошибок (будут пропущены):", data.willFailCount));
        modalSummary.replaceChildren(summaryRow);

        const hasActionable = currentPreviewItems.length > 0;
        modalAccept.disabled = !hasActionable;
        modalAccept.title = hasActionable ? "" : "Нет операций для выполнения";
    }

    function openModal() {
        overlay.style.display = "block";
        document.body.style.overflow = "hidden";
    }
    function closeModal() {
        overlay.style.display = "none";
        document.body.style.overflow = "";
    }
    function openResultModal(title, contentNodes) {
        resultTitle.textContent = title;
        resultBody.replaceChildren(...contentNodes);
        resultOverlay.style.display = "block";
    }
    function closeResultModal() {
        resultOverlay.style.display = "none";
        document.body.style.overflow = "";
    }

    overlay.addEventListener("click", e => { if (e.target === overlay) closeModal(); });
    resultOverlay.addEventListener("click", e => { if (e.target === resultOverlay) closeResultModal(); });

    previewBtn.addEventListener("click", async () => {
        const items = collectSelectedItems();
        if (!items.length) return;

        previewBtn.disabled = true;
        previewBtn.textContent = "Анализ...";

        try {
            const data = await postJson("BatchPreview", { items });
            renderPreview(data);
            openModal();
        } catch (ex) {
            alert(`Ошибка при формировании предварительного просмотра:\n${ex.message}`);
        } finally {
            previewBtn.disabled = false;
            previewBtn.replaceChildren(makeSvgIcon("icon-zap", "ui-icon ui-icon-sm"), document.createTextNode(" Применить действия"));
            updateUI();
        }
    });

    modalCancel.addEventListener("click", closeModal);

    modalAccept.addEventListener("click", async () => {
        if (!currentPreviewItems.length) return;

        modalAccept.disabled = true;
        modalAccept.textContent = "Постановка в очередь...";
        modalCancel.disabled = true;

        try {
            const data = await postJson("BatchConfirm", { items: currentPreviewItems });
            closeModal();

            const nodes = [];
            const stack = document.createElement("div");
            stack.style.cssText = "display:flex;flex-direction:column;gap:10px;margin-bottom:12px";

            if (data.queuedCount > 0) {
                const okAlert = document.createElement("div");
                okAlert.className = "alert alert-success";
                okAlert.style.marginBottom = "0";
                const iconWrap = document.createElement("span");
                iconWrap.className = "alert-icon";
                iconWrap.appendChild(makeSvgIcon("icon-check-circle", "ui-icon ui-icon-md"));
                const msgDiv = document.createElement("div");
                msgDiv.appendChild(document.createTextNode("Поставлено в очередь: "));
                const strong = document.createElement("strong");
                strong.textContent = String(data.queuedCount);
                msgDiv.appendChild(strong);
                msgDiv.appendChild(document.createTextNode(" операций"));
                okAlert.appendChild(iconWrap);
                okAlert.appendChild(msgDiv);
                stack.appendChild(okAlert);
            }

            if (data.skippedCount > 0) {
                const warnAlert = document.createElement("div");
                warnAlert.className = "alert alert-warning";
                warnAlert.style.marginBottom = "0";
                const iconWrap = document.createElement("span");
                iconWrap.className = "alert-icon";
                iconWrap.appendChild(makeSvgIcon("icon-alert-triangle", "ui-icon ui-icon-md"));
                const body = document.createElement("div");
                body.style.flex = "1";
                const headerDiv = document.createElement("div");
                headerDiv.appendChild(document.createTextNode("Пропущено: "));
                const strong = document.createElement("strong");
                strong.textContent = String(data.skippedCount);
                headerDiv.appendChild(strong);
                body.appendChild(headerDiv);

                if (data.messages && data.messages.length) {
                    const ul = document.createElement("ul");
                    ul.style.cssText = "margin:6px 0 0 16px;font-size:12px";
                    data.messages.forEach(m => {
                        const li = document.createElement("li");
                        li.style.marginBottom = "3px";
                        li.textContent = String(m ?? "");
                        ul.appendChild(li);
                    });
                    body.appendChild(ul);
                }

                warnAlert.appendChild(iconWrap);
                warnAlert.appendChild(body);
                stack.appendChild(warnAlert);
            }
            nodes.push(stack);

            if (data.queuedCount > 0) {
                const hint = document.createElement("div");
                hint.className = "text-muted text-sm";
                hint.style.marginTop = "6px";
                hint.appendChild(document.createTextNode("Воркер обработает задачи в фоновом режиме. Статус отображается в "));
                const link = document.createElement("a");
                link.href = "/packages";
                link.textContent = "реестре";
                hint.appendChild(link);
                hint.appendChild(document.createTextNode("."));
                nodes.push(hint);
            }

            openResultModal("Операции поставлены в очередь", nodes);

            getAllCheckboxes().forEach(cb => {
                cb.checked = false;
                enableSelectForRow(cb, false);
            });
            if (selectAll) selectAll.checked = false;
            updateUI();

        } catch (ex) {
            alert(`Ошибка при постановке в очередь:\n${ex.message}`);
        } finally {
            modalAccept.disabled = false;
            modalAccept.replaceChildren(makeSvgIcon("icon-check-circle", "ui-icon ui-icon-sm"), document.createTextNode(" Принять и поставить в очередь"));
            modalCancel.disabled = false;
        }
    });

    resultClose.addEventListener("click", closeResultModal);

    document.addEventListener("keydown", e => {
        if (e.key !== "Escape") return;
        if (resultOverlay.style.display !== "none") closeResultModal();
        else if (overlay.style.display !== "none") closeModal();
    });

    updateUI();
})();
