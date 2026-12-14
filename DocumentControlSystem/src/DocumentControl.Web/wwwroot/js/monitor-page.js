document.addEventListener("DOMContentLoaded", () => {
    if (typeof MonitorEventFilter === "function") {
        new MonitorEventFilter({
            tableId: "monitor-events-table",
            triggerBtnId: "monitor-page-filter-btn",
            popupId: "monitor-page-filter-popup",
            badgeId: "monitor-page-filter-badge"
        });
    }
});
