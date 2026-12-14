/**
 * DocumentControl — Monitor Event Filter
 * Поддерживает клиентскую фильтрацию по виду события, временным диапазонам,
 * текстовому поиску по путям и файлам, а также сохранение состояния под конкретным пользователем (localStorage).
 */
class MonitorEventFilter {
    constructor(options) {
        this.tableId = options.tableId;
        this.triggerBtnId = options.triggerBtnId;
        this.popupId = options.popupId;
        this.badgeId = options.badgeId;
        this.onFilterApplied = options.onFilterApplied; // Callback для внешних счетчиков (например, пакетных действий)
        this.userName = window.CURRENT_USER || document.body?.dataset?.currentUser || "default";
        this.storageKey = "dcs_monitor_filter_" + encodeURIComponent(this.userName);

        this.init();
    }

    init() {
        this.table = document.getElementById(this.tableId);
        this.btn = document.getElementById(this.triggerBtnId);
        this.popup = document.getElementById(this.popupId);
        this.badge = document.getElementById(this.badgeId);

        if (!this.btn || !this.popup) return;

        // Поля внутри модального окна фильтра
        this.inputSearch = this.popup.querySelector(".filter-search-input");
        this.selectType = this.popup.querySelector(".filter-type-select");
        this.selectTime = this.popup.querySelector(".filter-time-select");
        this.customTimeBox = this.popup.querySelector(".filter-custom-time-box");
        this.inputFrom = this.popup.querySelector(".filter-time-from");
        this.inputTo = this.popup.querySelector(".filter-time-to");
        this.btnApply = this.popup.querySelector(".filter-apply-btn");
        this.btnReset = this.popup.querySelector(".filter-reset-btn");
        this.btnClose = this.popup.querySelector(".filter-close-btn");

        // Открытие / закрытие окна фильтра по клику на кнопку
        this.btn.addEventListener("click", (e) => {
            e.stopPropagation();
            this.togglePopup();
        });

        // Закрытие при клике мимо всплывающего окна
        document.addEventListener("click", (e) => {
            if (this.popup.style.display !== "none" && !this.popup.contains(e.target) && !this.btn.contains(e.target)) {
                this.closePopup();
            }
        });

        // Предотвращение всплытия кликов внутри окна
        this.popup.addEventListener("click", (e) => {
            e.stopPropagation();
        });

        // Крестик закрытия
        if (this.btnClose) {
            this.btnClose.addEventListener("click", () => this.closePopup());
        }

        // Переключение отображения кастомных дат времени
        if (this.selectTime) {
            this.selectTime.addEventListener("change", () => {
                if (this.customTimeBox) {
                    this.customTimeBox.style.display = this.selectTime.value === "custom" ? "grid" : "none";
                }
            });
        }

        // Кнопка Применить
        if (this.btnApply) {
            this.btnApply.addEventListener("click", () => {
                this.saveAndApply();
                this.closePopup();
            });
        }

        // Кнопка Отмена / Сбросить
        if (this.btnReset) {
            this.btnReset.addEventListener("click", () => {
                this.resetFilter();
                this.closePopup();
            });
        }

        // Enter в поле поиска запускает фильтрацию
        if (this.inputSearch) {
            this.inputSearch.addEventListener("keydown", (e) => {
                if (e.key === "Enter") {
                    e.preventDefault();
                    this.saveAndApply();
                    this.closePopup();
                }
            });
        }

        // Загрузка и применение сохраненного фильтра из localStorage пользователя
        this.loadAndApply();
    }

    togglePopup() {
        if (this.popup.style.display === "none" || !this.popup.style.display) {
            this.openPopup();
        } else {
            this.closePopup();
        }
    }

    openPopup() {
        this.popup.style.display = "block";
        if (this.inputSearch) {
            this.inputSearch.focus();
        }
    }

    closePopup() {
        this.popup.style.display = "none";
    }

    loadAndApply() {
        try {
            const raw = localStorage.getItem(this.storageKey);
            if (!raw) {
                this.applyFilter(null);
                return;
            }
            const state = JSON.parse(raw);
            if (this.inputSearch) this.inputSearch.value = state.text || "";
            if (this.selectType) this.selectType.value = state.type || "";
            if (this.selectTime) {
                this.selectTime.value = state.time || "all";
                if (this.customTimeBox) {
                    this.customTimeBox.style.display = state.time === "custom" ? "grid" : "none";
                }
            }
            if (this.inputFrom) this.inputFrom.value = state.from || "";
            if (this.inputTo) this.inputTo.value = state.to || "";

            this.applyFilter(state);
        } catch (e) {
            console.warn("Failed to load monitor filter", e);
            this.applyFilter(null);
        }
    }

    saveAndApply() {
        const state = {
            text: this.inputSearch ? this.inputSearch.value.trim() : "",
            type: this.selectType ? this.selectType.value : "",
            time: this.selectTime ? this.selectTime.value : "all",
            from: this.inputFrom ? this.inputFrom.value : "",
            to: this.inputTo ? this.inputTo.value : ""
        };

        const isFiltered = !!(state.text || state.type || (state.time && state.time !== "all"));

        if (isFiltered) {
            localStorage.setItem(this.storageKey, JSON.stringify(state));
        } else {
            localStorage.removeItem(this.storageKey);
        }

        this.applyFilter(isFiltered ? state : null);
    }

    resetFilter() {
        if (this.inputSearch) this.inputSearch.value = "";
        if (this.selectType) this.selectType.value = "";
        if (this.selectTime) this.selectTime.value = "all";
        if (this.customTimeBox) this.customTimeBox.style.display = "none";
        if (this.inputFrom) this.inputFrom.value = "";
        if (this.inputTo) this.inputTo.value = "";

        localStorage.removeItem(this.storageKey);
        this.applyFilter(null);
    }

    applyFilter(state) {
        this.table = document.getElementById(this.tableId);
        const isFiltered = !!(state && (state.text || state.type || (state.time && state.time !== "all")));

        if (!this.table) {
            this.updateBadge(isFiltered, 0, 0);
            if (typeof this.onFilterApplied === "function") {
                this.onFilterApplied(0, 0, isFiltered);
            }
            return;
        }

        const rows = this.table.querySelectorAll("tbody tr.monitor-row");

        let visibleCount = 0;
        const now = Date.now();

        let timeCutoff = 0;
        let customFromMs = 0;
        let customToMs = Infinity;

        if (state && state.time) {
            if (state.time === "15m") timeCutoff = now - 15 * 60 * 1000;
            else if (state.time === "1h") timeCutoff = now - 60 * 60 * 1000;
            else if (state.time === "4h") timeCutoff = now - 4 * 3600 * 1000;
            else if (state.time === "24h") timeCutoff = now - 24 * 3600 * 1000;
            else if (state.time === "custom") {
                if (state.from) customFromMs = new Date(state.from).getTime();
                if (state.to) customToMs = new Date(state.to).getTime();
            }
        }

        const searchText = (state && state.text) ? state.text.toLowerCase() : "";
        const matchType = (state && state.type) ? state.type.toLowerCase() : "";

        rows.forEach(tr => {
            const rowType = (tr.dataset.eventType || "").toLowerCase();
            const rowTime = parseInt(tr.dataset.eventTime || "0", 10);
            const rowPath = (tr.dataset.eventPath || "").toLowerCase();
            const rowOldPath = (tr.dataset.eventOldpath || "").toLowerCase();

            let matches = true;

            // Текстовый фильтр
            if (searchText) {
                if (!rowPath.includes(searchText) && !rowOldPath.includes(searchText)) {
                    matches = false;
                }
            }

            // Фильтр по типу события
            if (matches && matchType) {
                if (rowType !== matchType) {
                    matches = false;
                }
            }

            // Фильтр по диапазону времени
            if (matches && state && state.time && state.time !== "all") {
                if (state.time === "custom") {
                    if (rowTime < customFromMs || rowTime > customToMs) {
                        matches = false;
                    }
                } else if (timeCutoff > 0) {
                    if (rowTime < timeCutoff) {
                        matches = false;
                    }
                }
            }

            if (matches) {
                tr.style.display = "";
                visibleCount++;
            } else {
                tr.style.display = "none";
            }
        });

        // Заглушка, если ничего не найдено
        let emptyBanner = this.table.parentElement.querySelector(".filter-empty-state");
        if (visibleCount === 0 && rows.length > 0) {
            if (!emptyBanner) {
                emptyBanner = document.createElement("div");
                emptyBanner.className = "filter-empty-state";
                emptyBanner.style.cssText = "padding:24px;text-align:center;color:var(--text-muted);font-size:13px";
                emptyBanner.innerHTML = "<svg class='ui-icon ui-icon-md ui-icon-muted' style='margin-right:6px'><use href='#icon-search'/></svg>Нет событий, соответствующих выбранным фильтрам.<br><button type='button' class='btn btn-ghost btn-sm' style='margin-top:8px'>Сбросить фильтр</button>";
                emptyBanner.querySelector("button").addEventListener("click", () => this.resetFilter());
                this.table.parentElement.appendChild(emptyBanner);
            }
            emptyBanner.style.display = "block";
            this.table.style.display = "none";
        } else {
            if (emptyBanner) emptyBanner.style.display = "none";
            this.table.style.display = "";
        }

        this.updateBadge(isFiltered, visibleCount, rows.length);

        if (typeof this.onFilterApplied === "function") {
            this.onFilterApplied(visibleCount, rows.length, isFiltered);
        }
    }

    updateBadge(isFiltered, visibleCount, totalCount) {
        if (!this.btn) return;
        if (isFiltered) {
            this.btn.classList.add("filter-active");
            if (this.badge) {
                this.badge.style.display = "inline-flex";
                if (totalCount > 0) {
                    this.badge.textContent = `${visibleCount}/${totalCount}`;
                    this.badge.title = `Фильтр активен: отобрано ${visibleCount} из ${totalCount} событий`;
                } else {
                    this.badge.textContent = "активен";
                    this.badge.title = "Фильтр активен (в буфере нет событий)";
                }
            }
        } else {
            this.btn.classList.remove("filter-active");
            if (this.badge) {
                this.badge.style.display = "none";
            }
        }
    }
}
