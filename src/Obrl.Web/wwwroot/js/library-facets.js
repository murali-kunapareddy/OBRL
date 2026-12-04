// Library side lists (authors, publishers): under 3 letters the search filters the names on the page;
// from 3 letters it asks the server for every author or publisher whose name contains them.
(function () {
    "use strict";
    var MIN = 3;

    function norm(s) { return (s || "").toLocaleLowerCase(); }

    document.querySelectorAll("[data-facet]").forEach(function (panel) {
        var input = panel.querySelector("[data-facet-search]");
        var list = panel.querySelector("[data-facet-list]");
        var empty = panel.querySelector("[data-facet-empty]");
        if (!input || !list) return;

        var endpoint = panel.getAttribute("data-facet-endpoint");
        var param = panel.getAttribute("data-facet-param");
        var chosen = panel.getAttribute("data-facet-chosen") || "";
        var booksTitle = panel.getAttribute("data-facet-books") || "{0}";
        var original = list.innerHTML;
        var showingOriginal = true;
        var timer = null;
        var pending = null;

        function isChosen(key) { return chosen !== "" && norm(key).trim() === norm(chosen).trim(); }

        // Keeps the category and the other list's choice; choosing the chosen item again removes it.
        function href(key) {
            var params = new URLSearchParams(window.location.search);
            params.delete("page");
            if (isChosen(key)) params.delete(param); else params.set(param, key);
            var qs = params.toString();
            return "/Library" + (qs ? "?" + qs : "");
        }

        function render(items) {
            list.textContent = "";
            items.forEach(function (item) {
                var li = document.createElement("li");
                var a = document.createElement("a");
                a.href = href(item.key);
                if (isChosen(item.key)) { a.className = "active"; a.setAttribute("aria-current", "true"); }
                var name = document.createElement("span");
                name.className = "text-truncate";
                name.textContent = item.name;
                var count = document.createElement("span");
                count.className = "cat-count";
                count.title = booksTitle.replace("{0}", item.count);
                count.textContent = "(" + item.count + ")";
                a.appendChild(name);
                a.appendChild(count);
                if (isChosen(item.key)) {
                    var x = document.createElement("i");
                    x.className = "bi bi-x-lg facet-clear";
                    x.setAttribute("aria-hidden", "true");
                    a.appendChild(x);
                }
                li.appendChild(a);
                list.appendChild(li);
            });
            showingOriginal = false;
            if (empty) empty.hidden = items.length > 0;
        }

        function filterOriginal(q) {
            if (!showingOriginal) { list.innerHTML = original; showingOriginal = true; }
            var shown = 0;
            list.querySelectorAll("[data-filter-text]").forEach(function (row) {
                var hit = q === "" || norm(row.getAttribute("data-filter-text")).indexOf(q) >= 0;
                row.hidden = !hit;
                if (hit) shown++;
            });
            if (empty) empty.hidden = shown > 0;
        }

        function search() {
            var q = input.value.trim();
            if (pending) { pending.abort(); pending = null; }
            if (q.length < MIN) { filterOriginal(norm(q)); return; }
            var controller = window.AbortController ? new AbortController() : null;
            pending = controller;
            panel.setAttribute("aria-busy", "true");
            fetch(endpoint + "?q=" + encodeURIComponent(q), { headers: { "Accept": "application/json" }, credentials: "same-origin", signal: controller ? controller.signal : undefined })
                .then(function (r) { if (!r.ok) throw new Error(r.status); return r.json(); })
                .then(function (items) { if (input.value.trim() === q) render(items); })
                .catch(function (e) { if (!e || e.name !== "AbortError") filterOriginal(norm(q)); })
                .finally(function () { panel.removeAttribute("aria-busy"); if (pending === controller) pending = null; });
        }

        input.addEventListener("input", function () {
            clearTimeout(timer);
            timer = setTimeout(search, input.value.trim().length < MIN ? 0 : 250);
        });
        // Enter must not submit anything; Escape clears the search.
        input.addEventListener("keydown", function (e) {
            if (e.key === "Enter") e.preventDefault();
            if (e.key === "Escape" && input.value) { input.value = ""; search(); e.stopPropagation(); }
        });
    });
})();
