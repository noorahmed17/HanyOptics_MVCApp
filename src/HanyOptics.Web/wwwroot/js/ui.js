// Look-and-feel behaviour of the app shell, nothing else: the light/dark theme and the
// sidebar on tablets and phones. No form, figure or saved data is touched here.
//
// Loaded in <head> without defer (see _Layout and _AuthLayout): the saved theme has to be
// on <html> before the first paint, or a dark-mode user sees the light page flash first.
// Everything that needs the page's elements waits for them below.
(function () {
    "use strict";

    var THEME_KEY = "ui.theme";
    var root = document.documentElement;

    // localStorage can refuse (private browsing, storage switched off). The theme is a
    // nicety: when it cannot be read or kept, the page simply stays light.
    function savedTheme() {
        try { return localStorage.getItem(THEME_KEY); } catch (e) { return null; }
    }

    function saveTheme(theme) {
        try { localStorage.setItem(THEME_KEY, theme); } catch (e) { /* stays for this page only */ }
    }

    function applyTheme(theme) {
        if (theme === "dark") root.setAttribute("data-theme", "dark");
        else root.removeAttribute("data-theme");
    }

    function isDark() {
        return root.getAttribute("data-theme") === "dark";
    }

    applyTheme(savedTheme());

    function whenReady(fn) {
        if (document.readyState === "loading") document.addEventListener("DOMContentLoaded", fn);
        else fn();
    }

    // ── Theme switch (foot of the sidebar) ───────────────────────────────
    whenReady(function () {
        var toggle = document.getElementById("themeToggle");
        if (!toggle) return;

        function sync() {
            toggle.setAttribute("aria-pressed", isDark() ? "true" : "false");
        }

        sync();
        toggle.addEventListener("click", function () {
            var next = isDark() ? "light" : "dark";
            applyTheme(next);
            saveTheme(next);
            sync();
        });
    });

    // ── Sidebar on a tablet or phone ─────────────────────────────────────
    // Below 1024px the sidebar sits off-screen (site.css). The menu button in the top bar
    // slides it in over the page; the dark backdrop or Escape slides it back. Following a
    // link needs nothing here - the next page loads with the sidebar closed.
    whenReady(function () {
        var app = document.getElementById("app");
        var menuButton = document.getElementById("menu-toggle");
        var overlay = document.getElementById("sidebar-overlay");
        var sidebar = document.getElementById("sidebar");
        if (!app || !menuButton || !overlay || !sidebar) return;

        function isOpen() {
            return app.classList.contains("menu-open");
        }

        function setOpen(open, focusButton) {
            app.classList.toggle("menu-open", open);
            menuButton.setAttribute("aria-expanded", open ? "true" : "false");
            menuButton.setAttribute("aria-label", open ? "إغلاق القائمة" : "فتح القائمة");

            // Keyboard users land inside the menu they opened, and back on the button
            // when they close it with Escape.
            if (open) {
                var first = sidebar.querySelector("a[href], summary, button");
                if (first) first.focus();
            } else if (focusButton || sidebar.contains(document.activeElement)) {
                // Never leave the focus inside a sidebar that is now hidden.
                menuButton.focus();
            }
        }

        menuButton.addEventListener("click", function () { setOpen(!isOpen(), false); });
        overlay.addEventListener("click", function () { setOpen(false, false); });
        document.addEventListener("keydown", function (e) {
            if (e.key === "Escape" && isOpen()) setOpen(false, true);
        });
    });
})();
