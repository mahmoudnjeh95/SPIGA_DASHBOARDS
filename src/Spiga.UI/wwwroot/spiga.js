// SPIGA Suivi Production: small motion helpers, no dependency (the plant
// PCs may be offline). Loaded by both hosts after spiga.css.
//  - KPI figures count up to their value when they appear or change.
//  - Cards get a soft spotlight that follows the pointer (--mx / --my).
//  - Buttons get a click ripple (data-ripple + --rx / --ry).
// Blazor owns the DOM: this file never adds or removes nodes inside
// components, it only changes the value of the existing text node (so
// Blazor's next update still finds it) and sets attributes it does not use.
(function () {
    "use strict";
    // Motion plays even with Windows animation effects off (reduced motion):
    // the servers and remote sessions have them off by default.

    // ---------- count-up ----------
    // "65,3 %", "1 234 kg", "+1,2 %", "12,5 t" -> animate the number only,
    // keep the prefix, suffix, decimals and thousands separator.
    var NUM = /[-+−]?\d{1,3}(?:[   ]\d{3})+(?:,\d+)?|[-+−]?\d+(?:,\d+)?/;
    var SELECTOR = ".kpi .v, .mini .v";
    var running = new WeakMap();

    function parse(text) {
        var m = NUM.exec(text);
        if (!m) return null;
        var raw = m[0];
        var sep = (/[   ]/.exec(raw) || [""])[0];
        var dec = raw.indexOf(",") >= 0 ? raw.length - raw.indexOf(",") - 1 : 0;
        var sign = raw.charAt(0) === "+" ? "+" : "";
        var minus = raw.charAt(0) === "−" ? "−" : "-";
        var value = parseFloat(raw.replace(/[   +]/g, "").replace("−", "-").replace(",", "."));
        if (!isFinite(value)) return null;
        return { pre: text.slice(0, m.index), post: text.slice(m.index + raw.length), sep: sep, dec: dec, sign: sign, minus: minus, value: value };
    }

    function format(p, v) {
        var s = Math.abs(v).toFixed(p.dec).split(".");
        if (p.sep) s[0] = s[0].replace(/\B(?=(\d{3})+(?!\d))/g, p.sep);
        var out = s.join(",");
        if (v < 0 && Number(out.replace(/\D/g, "")) !== 0) out = p.minus + out;
        else if (p.sign && v > 0) out = "+" + out;
        return p.pre + out + p.post;
    }

    function countUp(el) {
        var node = el.firstChild;
        if (!node || node.nodeType !== 3 || el.childNodes.length !== 1) return;
        var target = node.nodeValue;
        // Back in the page with the figure it already showed (unlocked): no count.
        if (el.__spDone === target) return;
        el.__spDone = null;
        el.__spTarget = target; // where it is going: measured by spiga-tv.js
        var prev = running.get(el);
        // The value it is already counting to: nothing new. (Its own frames
        // never come back here: write() drops their mutation records. Telling
        // them apart by text did not work: a new "0" from Blazor looked like
        // the first frame of the old count, which then went on to the old value.)
        if (prev && target === prev.target) return;
        if (prev) { cancelAnimationFrame(prev.raf); clearTimeout(prev.timer); }
        var p = parse(target);
        if (!p || p.value === 0) { running.delete(el); return; }
        var from = prev && prev.p ? prev.current : 0;
        var start = performance.now(), dur = 900 + Math.min(600, Math.abs(p.value - from) > 999 ? 400 : 0);
        var state = { target: target, p: p, current: from, written: null, raf: 0, timer: 0 };
        running.set(el, state);
        function frame() {
            if (node.parentNode !== el) { running.delete(el); return; }   // Blazor replaced it
            var t = Math.max(0, Math.min(1, (performance.now() - start) / dur));
            var e = 1 - Math.pow(1 - t, 4);
            state.current = from + (p.value - from) * e;
            write(node, state.written = t < 1 ? format(p, state.current) : target);
            if (t < 1) state.raf = requestAnimationFrame(frame);
            else { cancelAnimationFrame(state.raf); clearTimeout(state.timer); el.__spDone = target; }
        }
        write(node, state.written = format(p, from));
        state.raf = requestAnimationFrame(frame);
        // Frames are paused while the view is hidden: the true value is
        // always written at the end, whatever happened in between.
        state.timer = setTimeout(function () { start = -1e9; frame(); }, dur + 100);
    }

    function scan(root) {
        if (!root.querySelectorAll) return;
        if (root.matches && root.matches(SELECTOR)) countUp(root);
        var list = root.querySelectorAll(SELECTOR);
        for (var i = 0; i < list.length; i++) countUp(list[i]);
    }

    // A frame of the count: written, and its mutation record dropped so the
    // observer only ever sees Blazor's own changes.
    function write(node, text) {
        node.nodeValue = text;
        var others = observer.takeRecords().filter(function (r) { return r.target !== node; });
        if (others.length) handle(others);
    }

    var observer = new MutationObserver(handle);

    // Each figure once per batch, after the whole batch is read: Blazor
    // inserts a tile and sets its text in the same batch, and the second
    // record, read after the count had started, found the count's own first
    // frame ("0") as the new value, stopped the count and left the "0".
    function handle(records) {
        var els = [];
        function add(el) { if (el && el.matches && el.matches(SELECTOR) && els.indexOf(el) < 0) els.push(el); }
        for (var i = 0; i < records.length; i++) {
            var r = records[i];
            if (r.type === "characterData") {
                add(r.target.parentNode);
            } else {
                for (var j = 0; j < r.addedNodes.length; j++) {
                    var n = r.addedNodes[j];
                    if (n.nodeType === 1) {
                        add(n);
                        if (n.querySelectorAll) {
                            var list = n.querySelectorAll(SELECTOR);
                            for (var k = 0; k < list.length; k++) add(list[k]);
                        }
                    }
                    else if (n.nodeType === 3) add(n.parentNode);
                }
            }
        }
        for (var e = 0; e < els.length; e++) countUp(els[e]);
    }

    function start() {
        observer.observe(document.body, { childList: true, subtree: true, characterData: true });
        scan(document.body);
    }
    if (document.readyState === "loading") document.addEventListener("DOMContentLoaded", start);
    else start();

    // ---------- card spotlight ----------
    var raf = 0, lastEvt = null;
    document.addEventListener("pointermove", function (e) {
        lastEvt = e;
        if (raf) return;
        raf = requestAnimationFrame(function () {
            raf = 0;
            var card = lastEvt.target && lastEvt.target.closest && lastEvt.target.closest(".spiga-root .card");
            if (!card) return;
            var r = card.getBoundingClientRect();
            card.style.setProperty("--mx", (lastEvt.clientX - r.left) + "px");
            card.style.setProperty("--my", (lastEvt.clientY - r.top) + "px");
        });
    }, { passive: true });

    // The wheel zooms an enlarged chart (SpigaChart): the page must not scroll.
    document.addEventListener("wheel", function (e) {
        if (e.target && e.target.closest && e.target.closest(".spiga-root .chart-zoom")) e.preventDefault();
    }, { passive: false });

    // ---------- click ripple ----------
    document.addEventListener("pointerdown", function (e) {
        var b = e.target && e.target.closest && e.target.closest(".spiga-root .bar, .spiga-root .seg, .spiga-root .tab, .spiga-root .rolebtn");
        if (!b || b.disabled) return;
        var r = b.getBoundingClientRect();
        b.style.setProperty("--rx", (e.clientX - r.left) + "px");
        b.style.setProperty("--ry", (e.clientY - r.top) + "px");
        b.removeAttribute("data-ripple");
        void b.offsetWidth; // restart the animation
        b.setAttribute("data-ripple", "");
        clearTimeout(b.__spRipple);
        b.__spRipple = setTimeout(function () { b.removeAttribute("data-ripple"); }, 650);
    }, { passive: true });
})();

// ---------- file export and printing (called by the screens) ----------
// A file built by the screen (CSV...), handed to the browser / WebView2
// download (the desktop app asks where to save it).
window.spigaDownload = function (name, mime, base64) {
    var bytes = atob(base64), buf = new Uint8Array(bytes.length);
    for (var i = 0; i < bytes.length; i++) buf[i] = bytes.charCodeAt(i);
    window.spigaSave(name, mime, buf);
};
// A large file, received in pieces (a .NET stream) rather than one message.
window.spigaDownloadStream = async function (name, mime, stream) {
    window.spigaSave(name, mime, await stream.arrayBuffer());
};
window.spigaSave = function (name, mime, buf) {
    var url = URL.createObjectURL(new Blob([buf], { type: mime }));
    var a = document.createElement("a");
    a.href = url; a.download = name; a.style.display = "none";
    document.body.appendChild(a); a.click();
    setTimeout(function () { URL.revokeObjectURL(url); a.remove(); }, 1000);
};
window.spigaPrint = function () { window.print(); };

// ---------- planning board (Planification des arrêts) ----------
// On a line's track: a click or a drag on an empty part picks a slot (the
// page asks what to plan in it); a click on a block shows its detail; a
// drag on a planned slot moves it, or its edge moves its start / end. The
// gesture is drawn here and sent to the page once, on release.
window.spigaBoard = {
    attach: function (root, page) {
        if (!root || root.__spBoard) return;
        var state = null;
        function frac(track, x) {
            var r = track.getBoundingClientRect();
            return r.width > 0 ? Math.min(1, Math.max(0, (x - r.left) / r.width)) : 0;
        }
        function down(e) {
            if (e.button !== 0) return;
            var block = e.target.closest(".pb-block");
            var track = e.target.closest(".pb-track");
            if (!track) return;
            if (block) {
                var r = block.getBoundingClientRect();
                // A narrow block keeps its middle half to be moved by.
                var edge = Math.min(8, r.width / 4);
                var mode = !block.hasAttribute("data-drag") ? "click"
                    : e.clientX - r.left < edge ? "Start" : r.right - e.clientX < edge ? "End" : "Move";
                state = { kind: "block", block: block, track: track, mode: mode, x: e.clientX,
                    left: parseFloat(block.style.left), width: parseFloat(block.style.width), moved: false };
            } else {
                var a = frac(track, e.clientX);
                var pick = document.createElement("div");
                pick.className = "pb-picking";
                track.appendChild(pick);
                state = { kind: "slot", track: track, a: a, b: a, pick: pick };
                draw();
            }
            track.setPointerCapture(e.pointerId);
            e.preventDefault();
        }
        function draw() {
            var lo = Math.min(state.a, state.b), hi = Math.max(state.a, state.b);
            state.pick.style.left = (lo * 100) + "%";
            state.pick.style.width = Math.max(0.4, (hi - lo) * 100) + "%";
        }
        function move(e) {
            if (!state) return;
            if (state.kind === "slot") {
                state.b = frac(state.track, e.clientX);
                draw();
                return;
            }
            var dx = e.clientX - state.x;
            if (Math.abs(dx) > 4) state.moved = true;
            if (!state.moved || state.mode === "click") return;
            var d = dx / state.track.getBoundingClientRect().width * 100;
            var s = state.block.style;
            if (state.mode === "Move") s.left = (state.left + d) + "%";
            else if (state.mode === "Start") { s.left = (state.left + d) + "%"; s.width = Math.max(0.5, state.width - d) + "%"; }
            else s.width = Math.max(0.5, state.width + d) + "%";
            state.block.classList.add("dragging");
        }
        function up(e) {
            if (!state) return;
            var s = state;
            state = null;
            try { s.track.releasePointerCapture(e.pointerId); } catch (_) { }
            var machine = s.track.getAttribute("data-machine");
            if (s.kind === "slot") {
                s.pick.remove();
                page.invokeMethodAsync("SlotPicked", machine, s.a, s.b);
            } else if (!s.moved || s.mode === "click") {
                page.invokeMethodAsync("BlockClicked", s.block.getAttribute("data-key"));
            } else {
                var delta = (e.clientX - s.x) / s.track.getBoundingClientRect().width;
                page.invokeMethodAsync("BlockMoved", s.block.getAttribute("data-key"), s.mode, delta);
            }
        }
        function cancel() {
            if (!state) return;
            if (state.pick) state.pick.remove();
            if (state.block) { state.block.style.left = state.left + "%"; state.block.style.width = state.width + "%"; state.block.classList.remove("dragging"); }
            state = null;
        }
        root.addEventListener("pointerdown", down);
        root.addEventListener("pointermove", move);
        root.addEventListener("pointerup", up);
        root.addEventListener("pointercancel", cancel);
        root.__spBoard = function () {
            root.removeEventListener("pointerdown", down);
            root.removeEventListener("pointermove", move);
            root.removeEventListener("pointerup", up);
            root.removeEventListener("pointercancel", cancel);
        };
    },
    detach: function (root) {
        if (root && root.__spBoard) { root.__spBoard(); root.__spBoard = null; }
    }
};

// ---------- The shell: menu drawer, arrival on a screen, tables, keys ----------
window.spigaShell = (function () {
    "use strict";
    var narrow = window.matchMedia("(max-width: 1023px)"), opener = null;
    function app() { return document.querySelector(".spiga-root .app"); }
    function main() { return document.querySelector(".spiga-root .main"); }

    // ----- the menu as a drawer (up to 1023 px, spiga.css) -----
    // Closed, it is out of the screen: inert, so the keyboard does not go in.
    function isOpen() { var a = app(); return !!a && a.hasAttribute("data-menu"); }
    function sync() {
        var a = app(), rail = a && a.querySelector(".rail"), m = main();
        if (!rail || a.classList.contains("rail-only")) return;
        var drawer = narrow.matches, open = drawer && isOpen();
        if (!drawer) a.removeAttribute("data-menu");
        rail.inert = drawer && !open;
        if (m) m.inert = open;
        var b = a.querySelector(".ctx-menu");
        if (b) b.setAttribute("aria-expanded", open ? "true" : "false");
    }
    function menu(open) {
        var a = app();
        if (!a || !narrow.matches || open === isOpen()) return;
        if (open) { opener = document.activeElement; a.setAttribute("data-menu", ""); } else a.removeAttribute("data-menu");
        sync();
        if (open) {
            showActive();
            var x = a.querySelector(".rail-close");
            if (x) x.focus({ preventScroll: true });
        } else if (opener && opener.isConnected) opener.focus({ preventScroll: true });
    }
    narrow.addEventListener("change", sync);

    // The entry of the screen shown, in sight in the menu.
    function showActive() {
        var nav = document.querySelector(".spiga-root .navwrap"), on = nav && nav.querySelector(".nav.active");
        if (!on) return;
        var n = nav.getBoundingClientRect(), r = on.getBoundingClientRect();
        if (r.top < n.top) nav.scrollTop -= n.top - r.top + 30;
        else if (r.bottom > n.bottom) nav.scrollTop += r.bottom - n.bottom + 30;
    }

    // ----- tables -----
    // A table that fits its card lets its titles stick under the top bar while
    // the page scrolls; a wider one scrolls sideways inside its card, its
    // titles with it (spiga.css .scroll[data-fits]).
    var BOXES = ".scroll, .grid-wrap";
    var sizes = new ResizeObserver(function (list) {
        list.forEach(function (e) { fit(e.target.matches(BOXES) ? e.target : e.target.closest(BOXES)); });
    });
    function fit(box) {
        var t = box && box.querySelector("table");
        if (!t || !box.clientWidth) return;
        // In a window there is no page to scroll: the box keeps its own height.
        var fits = !box.closest("dialog, [role=dialog]") && t.offsetWidth <= box.clientWidth + 1;
        if (fits !== box.hasAttribute("data-fits")) box.toggleAttribute("data-fits", fits);
        more(box);
    }
    function more(box) {
        box.toggleAttribute("data-more", !box.hasAttribute("data-fits") && box.scrollLeft + box.clientWidth < box.scrollWidth - 2);
    }
    function watch(root) {
        if (!root.querySelectorAll) return;
        var list = Array.prototype.slice.call(root.querySelectorAll(BOXES));
        if (root.matches(BOXES)) list.push(root);
        var up = root.closest(BOXES);
        if (up) list.push(up);
        list.forEach(function (box) {
            if (!box.__spFit) {
                box.__spFit = true;
                sizes.observe(box);
                box.addEventListener("scroll", function () { more(box); }, { passive: true });
            }
            var t = box.querySelector("table");
            if (t && t !== box.__spTable) { box.__spTable = t; sizes.observe(t); fit(box); }
        });
        if (root.matches(".app") || root.querySelector(".app")) sync();
    }
    function start() {
        new MutationObserver(function (records) {
            records.forEach(function (r) { r.addedNodes.forEach(function (n) { if (n.nodeType === 1) watch(n); }); });
        }).observe(document.body, { childList: true, subtree: true });
        watch(document.body);
    }
    if (document.body) start(); else document.addEventListener("DOMContentLoaded", start);

    // ----- clicks and keys -----
    document.addEventListener("click", function (e) {
        var t = e.target && e.target.closest ? e.target : null;
        if (!t) return;
        var skip = t.closest("[data-sp-skip]");
        if (skip) {
            e.preventDefault(); e.stopPropagation();
            var c = document.getElementById("contenu");
            if (c) c.focus();
            return;
        }
        var b = t.closest("[data-sp-menu]");
        if (b) menu(b.getAttribute("data-sp-menu") === "open");
        else if (t.closest(".rail a")) menu(false);
    }, true);
    document.addEventListener("keydown", function (e) {
        if (e.key === "Escape" && isOpen()) { menu(false); return; }
        // A row or a day that answers to a click (tabindex="0"): Enter and
        // Space do the same, unless the key is for something inside it.
        if ((e.key === "Enter" || e.key === " ") && !e.repeat && e.target && e.target.matches
            && e.target.matches("tr.clickable[tabindex], [data-sp-click]")) {
            e.preventDefault();
            e.target.click();
        }
    });

    return {
        // Another screen is shown (AppShell).
        arrived: function (name, first) {
            document.title = name && name !== "Usine" ? name + " · SPIGA" : "SPIGA Suivi Production";
            menu(false);
            sync();
            showActive();
            if (first) return;
            var m = main();
            if (m) m.scrollTo({ top: 0, behavior: "instant" });
            // The keyboard and the screen reader go to the new screen, unless
            // it already put the focus somewhere in it.
            var a = document.activeElement, c = document.getElementById("contenu");
            if (c && (!a || a === document.body || !c.contains(a))) c.focus({ preventScroll: true });
        },
        visible: function () { return !document.hidden; },
        recall: function (key) { try { return localStorage.getItem(key); } catch (_) { return null; } },
        keep: function (key, value) { try { if (value) localStorage.setItem(key, value); else localStorage.removeItem(key); } catch (_) { } },
        // The messages (ToastHost), above everything, modal windows included.
        toasts: function (el, shown) {
            if (!el || !el.showPopover) return;
            try {
                if (el.matches(":popover-open")) el.hidePopover();
                if (shown) el.showPopover();
            } catch (_) { }
        },
        // Brings an element of the page into view and gives it the focus: a
        // form opened far from the button that opened it.
        // The first match; given again when the page, still being redrawn,
        // took the focus away.
        focus: function (selector) {
            function go() {
                var el = document.querySelector(selector);
                if (!el) return;
                el.focus();
                // A refused field in the middle: clear of the message at the bottom.
                if (el.getAttribute("aria-invalid") === "true") el.scrollIntoView({ block: "center" });
            }
            go();
            setTimeout(function () { if (!document.activeElement || document.activeElement === document.body) go(); }, 150);
        },
        reveal: function (el) {
            if (!el) return;
            el.scrollIntoView({ block: "nearest", behavior: "smooth" });
            var f = el.matches("input, select, textarea, button, a") ? el : el.querySelector("input:not([type=hidden]), select, textarea, button");
            if (f) f.focus({ preventScroll: true });
        },
        // What a choice in a list opened, when it is under the list (narrow
        // screens) and out of view; beside the list, nothing moves.
        showOpened: function (el) {
            if (!el) return;
            var top = el.getBoundingClientRect().top;
            if (top >= 0 && top < window.innerHeight * 0.6) return;
            el.scrollIntoView({ block: "start", behavior: "smooth" });
            el.focus({ preventScroll: true });
        }
    };
})();

// ---------- Windows over the page (Dialog.razor) ----------
// The browser's modal <dialog>: it keeps the keyboard inside and the page out
// of reach by itself. Escape and a click beside it are sent to the component,
// which decides.
window.spigaDialog = (function () {
    "use strict";
    var open = {};
    function cancelled(d) { d.ref.invokeMethodAsync("Cancelled").catch(function () { }); }
    return {
        open: function (el, ref, id, backdrop) {
            if (!el) return;
            var d = open[id] = { el: el, ref: ref, backdrop: backdrop, back: document.activeElement, down: false };
            el.addEventListener("cancel", function (e) { if (e.target === el) { e.preventDefault(); cancelled(d); } });
            // Closed by the browser itself (Escape twice): shown again if the
            // page keeps it.
            el.addEventListener("close", function (e) {
                if (e.target !== el || open[id] !== d) return;
                cancelled(d);
                setTimeout(function () { if (open[id] === d && el.isConnected && !el.open) el.showModal(); }, 400);
            });
            // Pressed and released beside it: a text selection that ends
            // outside is not a click beside.
            el.addEventListener("pointerdown", function (e) { d.down = e.target === el; });
            el.addEventListener("click", function (e) { if (e.target === el && d.down && d.backdrop) cancelled(d); });
            if (el.showModal) el.showModal(); else el.setAttribute("open", "");
            // The browser starts on the cross: start on the first field instead.
            if (!el.querySelector("[autofocus]")) {
                var first = el.querySelector(".dlg-body :is(input, select, textarea, button, a[href]):not([disabled])");
                if (first) first.focus({ preventScroll: true });
            }
        },
        set: function (id, backdrop) { if (open[id]) open[id].backdrop = backdrop; },
        closed: function (id) {
            var d = open[id];
            delete open[id];
            if (!d) return;
            if (d.el.isConnected && d.el.close) d.el.close();
            // The browser gives the focus back only when it closes the window
            // itself; here Blazor has already removed it.
            var a = document.activeElement;
            if (d.back && d.back.isConnected && (!a || a === document.body)) d.back.focus({ preventScroll: true });
        }
    };
})();

// ---------- Inactivity lock (Routes.razor) ----------
// The open screens leave the document while the session is locked: nothing of
// them can be read or reached in the page, by the eye, the keyboard, a screen
// reader or the browser's tools. Blazor keeps its own references to the nodes
// and goes on updating them; they come back as they were (typed text, scroll,
// focus, open windows). Only the server knows the key that brings them back.
window.spigaUnder = (function () {
    "use strict";
    var kept = null, last = null;
    // The field being typed in when the lock came: already out of focus when
    // hide() is called (the screens are hidden first, by the server).
    document.addEventListener("focusin", function (e) { if (!e.target.closest(".gate, dialog.dlg[data-lock]")) last = e.target; }, true);
    return {
        hide: function (key) {
            if (kept) return;
            var host = document.querySelector(".spiga-root > .under-host"), under = host && host.firstElementChild;
            if (!under) return;
            var scrolls = [];
            under.querySelectorAll("*").forEach(function (el) { if (el.scrollTop || el.scrollLeft) scrolls.push([el, el.scrollTop, el.scrollLeft]); });
            kept = { key: key, host: host, under: under, scrolls: scrolls, focus: last && under.contains(last) ? last : null, title: document.title };
            host.removeChild(under);
            document.title = "Session verrouillée · SPIGA";
        },
        show: function (key) {
            var k = kept;
            if (!k || k.key !== key) return;
            kept = null;
            if (!k.host.isConnected) return; // signed out meanwhile
            k.host.appendChild(k.under);
            document.title = k.title;
            k.under.querySelectorAll("dialog[open]").forEach(function (d) { d.removeAttribute("open"); d.showModal(); });
            var toasts = k.under.querySelector(".toasts");
            if (toasts && toasts.querySelector(".toast")) window.spigaShell.toasts(toasts, true);
            k.scrolls.forEach(function (s) { s[0].scrollTo({ top: s[1], left: s[2], behavior: "instant" }); });
            if (k.focus && k.focus.isConnected) k.focus.focus({ preventScroll: true });
        }
    };
})();

// ---------- Page behaviours without inline handlers ----------
// The Content-Security-Policy of the site refuses inline scripts, onclick=
// and onerror= attributes included. The markup marks the elements instead:
//  - data-sp-fullscreen: a button that toggles full screen (must run in the
//    click itself, the browser refuses it after a server round trip);
//  - data-sp-fallback: a picture that removes itself when its file is
//    missing, so the drawing under it comes back (error does not bubble:
//    caught on the way down).
document.addEventListener("click", function (e) {
    var t = e.target && e.target.closest && e.target.closest("[data-sp-fullscreen]");
    if (t && window.spigaTv) window.spigaTv.fullscreen();
});
document.addEventListener("error", function (e) {
    var img = e.target;
    if (!img || img.tagName !== "IMG" || !img.hasAttribute("data-sp-fallback")) return;
    if (img.parentNode) img.parentNode.classList.remove("has-file");
    img.remove();
}, true);

// ---------- Back after a server restart (deployment, app pool recycle) ----------
// A Blazor Server page lives in a connection the new version of the site
// cannot take over. Every page (kiosk, TV, office PC) watches the state
// Blazor marks on #components-reconnect-modal (App.razor) and:
//  - "show": Blazor retries by itself (a network blip comes back as it was);
//  - "rejected": the server is a new one: reload once /health answers 200;
//  - "failed": Blazor gave up: once /health answers 200, resume if the
//    server still knows the page, else reload.
// /health answers 200 only when the site runs: while it is offline IIS
// answers 503 (app_offline.htm), a page reloaded then would stay stuck on
// that answer. The tab's sign-in comes back with the reload.
window.spigaReconnect = (function () {
    var retryMs = 5000, reloading = false, waiting = false;
    function state() {
        var m = document.getElementById("components-reconnect-modal");
        var c = (m && m.className) || "";
        if (c.indexOf("components-reconnect-rejected") >= 0) return "rejected";
        if (c.indexOf("components-reconnect-failed") >= 0) return "failed";
        if (c.indexOf("components-reconnect-show") >= 0) return "show";
        return "";
    }
    function serverUp() {
        return fetch("health", { cache: "no-store" })
            .then(function (r) { return r.ok; }, function () { return false; });
    }
    function reload() {
        if (reloading) return;
        reloading = true;
        // Nobody may be there to answer « Quitter la page ? » (LeaveGuard):
        // what was typed went away with the old server.
        window.addEventListener("beforeunload", function (e) { e.stopImmediatePropagation(); }, true);
        location.reload();
    }
    function tick() {
        var s = state();
        if (s !== "rejected" && s !== "failed") { waiting = false; return; }
        serverUp().then(function (up) {
            if (!up) { setTimeout(tick, retryMs); return; }
            if (state() === "rejected" || !window.Blazor || !window.Blazor.reconnect) { reload(); return; }
            Promise.resolve(window.Blazor.reconnect()).then(
                function (resumed) { if (resumed) waiting = false; else reload(); },
                reload);
        });
    }
    function check() {
        if (waiting || reloading) return;
        var s = state();
        if (s === "rejected" || s === "failed") { waiting = true; tick(); }
    }
    function start() {
        new MutationObserver(check).observe(document.body, { subtree: true, childList: true, attributes: true, attributeFilter: ["class"] });
        check();
    }
    if (document.body) start(); else document.addEventListener("DOMContentLoaded", start);
    return { state: state };
})();

// ---------- Écran TV (TvLayout) ----------
// A wall screen: it keeps showing its last slide while the connection to
// the server is down, without the reconnection banner. The page comes back
// by itself after a deployment (spigaReconnect below).
window.spigaTv = {
    enable: function () {
        if (window.__spTv) return;
        window.__spTv = true;
        document.documentElement.classList.add("spiga-tv");
        // The slide fills the screen (spiga-tv.js).
        if (window.spigaTvFit) window.spigaTvFit.start();
        // F11: full screen (in the desktop TV window too, where the keys go to the page).
        document.addEventListener("keydown", function (e) {
            if (e.key === "F11") { e.preventDefault(); window.spigaTv.fullscreen(); }
        });
    },
    fullscreen: function () {
        var el = document.documentElement;
        if (document.fullscreenElement) document.exitFullscreen();
        else if (el.requestFullscreen) el.requestFullscreen().catch(function () { });
    }
};
