(function () {
    "use strict";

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
})();
