// Look-and-feel behaviour of the app shell, nothing else: the light/dark theme and the
// sidebar on tablets and phones. No form, figure or saved data is touched here.
//
// Loaded in <head> without defer (see _Layout and _AuthLayout): the saved theme has to be
// on <html> before the first paint, or a dark-mode user sees the light page flash first.
// Everything that needs the page's elements waits for them below.
// ── Numbers on screen ────────────────────────────────────────────────
// The same rule as the pages' DisplayNumber (C#): Western digits, "," between thousands,
// "." before the piasters, and no decimals on a whole figure. Display only - the result is
// never put in a field that is posted or read back.
window.formatNumber = function (value) {
    "use strict";
    // Halves round away from zero, as in C#. A binary float holds 1.005 as 1.00499999999999989,
    // so the piasters are first cut back to 15 digits (100.5) and only then rounded.
    var raw = Number(value) || 0;
    var cents = Math.round(Number((Math.abs(raw) * 100).toPrecision(15)));
    var n = (raw < 0 ? -cents : cents) / 100;
    var digits = Math.abs(n).toLocaleString("en-US", {
        minimumFractionDigits: n % 1 ? 2 : 0,
        maximumFractionDigits: 2
    });
    return (n < 0 ? "− " : "") + digits;
};
window.formatMoney = function (value) {
    "use strict";
    return window.formatNumber(value) + " ج";
};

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
    // slides it in over the page; its own close button, the dark backdrop or Escape slides it
    // back, and so does widening the window to desktop size. While it is open the page behind
    // it is inert, so Tab stays in the menu. Following a link closes it too: Back can bring
    // the page back from the browser's cache exactly as it was left.
    whenReady(function () {
        var app = document.getElementById("app");
        var menuButton = document.getElementById("menu-toggle");
        var overlay = document.getElementById("sidebar-overlay");
        var sidebar = document.getElementById("sidebar");
        var content = document.getElementById("content");
        var closeButton = document.getElementById("menu-close");
        if (!app || !menuButton || !overlay || !sidebar || !content || !closeButton) return;

        // The same width as the off-screen sidebar in site.css.
        var narrow = window.matchMedia("(max-width: 1023px)");

        function isOpen() {
            return app.classList.contains("menu-open");
        }

        function setOpen(open, focusButton) {
            app.classList.toggle("menu-open", open);
            content.inert = open; // before the focus below: the menu button is inside it
            menuButton.setAttribute("aria-expanded", open ? "true" : "false");
            menuButton.setAttribute("aria-label", open ? "إغلاق القائمة" : "فتح القائمة");

            // Keyboard users land inside the menu they opened, and back on the button
            // when they close it with Escape.
            if (open) {
                var first = sidebar.querySelector("a[href], summary, button");
                if (first) first.focus();
            } else if (narrow.matches && (focusButton || sidebar.contains(document.activeElement))) {
                // Never leave the focus inside a sidebar that is now hidden.
                menuButton.focus();
            }
        }

        menuButton.addEventListener("click", function () { setOpen(!isOpen(), false); });
        overlay.addEventListener("click", function () { setOpen(false, false); });
        closeButton.addEventListener("click", function () { setOpen(false, true); });
        sidebar.addEventListener("click", function (e) {
            if (isOpen() && e.target.closest("a[href]")) setOpen(false, false);
        });
        // A page restored from the back/forward cache keeps the menu and inert as they were.
        window.addEventListener("pageshow", function () {
            if (isOpen()) setOpen(false, false);
        });
        document.addEventListener("keydown", function (e) {
            if (e.key === "Escape" && isOpen()) setOpen(false, true);
        });
        narrow.addEventListener("change", function () {
            if (!narrow.matches && isOpen()) setOpen(false, false);
        });
    });

    // ── (i) notes ────────────────────────────────────────────────────────
    // A button.info-tip-btn (Views/Shared/_InfoTip.cshtml) shows and hides the note that sits
    // right after it. One listener on the document, so a note in a window that is loaded
    // later (the order window) works with no further set-up. It listens while the click is still
    // travelling down (the third argument), because the windows stop a click from bubbling up
    // (onclick="event.stopPropagation()") so that a click inside one does not close it.
    // Escape closes the open ones.
    document.addEventListener("click", function (e) {
        var btn = e.target.closest ? e.target.closest(".info-tip-btn") : null;
        if (!btn) return;
        var text = btn.parentNode.querySelector(".info-tip-text");
        if (!text) return;
        var open = btn.getAttribute("aria-expanded") !== "true";
        btn.setAttribute("aria-expanded", open ? "true" : "false");
        text.hidden = !open;
    }, true);
    document.addEventListener("keydown", function (e) {
        if (e.key !== "Escape") return;
        document.querySelectorAll(".info-tip-btn[aria-expanded=true]").forEach(function (b) {
            b.setAttribute("aria-expanded", "false");
            var text = b.parentNode.querySelector(".info-tip-text");
            if (text) text.hidden = true;
        });
    });

    // ── Tabs ─────────────────────────────────────────────────────────────
    // Any block marked data-tabs that holds a [role=tablist] of [role=tab] buttons, each with
    // aria-controls pointing at a [role=tabpanel]. The server renders the first tab selected
    // and the other panels hidden; this only switches between them.
    //   - click, or Left/Right/Home/End on the focused tab (Left is "next" in a right-to-left page)
    //   - an address ending in #<panel id> opens that panel, also when it changes later
    //   - the chosen tab is written to the address with replaceState (no history entries)
    // Printing shows every panel (site.css), so nothing here is needed for it.
    whenReady(function () {
        document.querySelectorAll("[data-tabs]").forEach(initTabs);
    });

    function initTabs(box) {
        var list = box.querySelector("[role=tablist]");
        if (!list) return;
        var tabs = Array.prototype.slice.call(list.querySelectorAll("[role=tab]"));
        var rtl = getComputedStyle(box).direction === "rtl";

        function panelOf(tab) {
            return document.getElementById(tab.getAttribute("aria-controls"));
        }

        function select(tab, focus, remember) {
            tabs.forEach(function (t) {
                var on = t === tab;
                t.classList.toggle("active", on);
                t.setAttribute("aria-selected", on ? "true" : "false");
                t.tabIndex = on ? 0 : -1;
                var panel = panelOf(t);
                if (panel) panel.hidden = !on;
            });
            if (focus) tab.focus();
            if (remember && window.history && history.replaceState) {
                history.replaceState(null, "", location.pathname + location.search + "#" + tab.getAttribute("aria-controls"));
            }
        }

        function fromHash() {
            // Read as it is: panel ids are plain ASCII, and decoding throws on a hash like "#%".
            var id = location.hash.slice(1);
            if (!id) return;
            var tab = tabs.filter(function (t) { return t.getAttribute("aria-controls") === id; })[0];
            if (!tab) return;
            select(tab, false, false);
            // The panel was hidden when the browser tried to jump to it, so do it now.
            var panel = panelOf(tab);
            if (panel && panel.scrollIntoView) panel.scrollIntoView();
        }

        tabs.forEach(function (tab, i) {
            tab.addEventListener("click", function () { select(tab, false, true); });
            tab.addEventListener("keydown", function (e) {
                var next = -1;
                if (e.key === "ArrowLeft") next = rtl ? i + 1 : i - 1;
                else if (e.key === "ArrowRight") next = rtl ? i - 1 : i + 1;
                else if (e.key === "Home") next = 0;
                else if (e.key === "End") next = tabs.length - 1;
                else return;
                e.preventDefault();
                select(tabs[(next + tabs.length) % tabs.length], true, true);
            });
        });

        fromHash();
        window.addEventListener("hashchange", fromHash);
    }
})();
