// Admin bulk upload: sends the chosen files one at a time, so each stays under the upload size limit and shows its
// own result. Without this script the form still works: the browser posts every file in one request.
(function () {
    var form = document.getElementById("bulk-form");
    if (!form || !window.fetch || !window.FormData) return;
    var input = document.getElementById("bulk-files");
    var start = document.getElementById("bulk-start");
    var box = document.getElementById("bulk-progress");
    var bar = document.getElementById("bulk-bar");
    var list = document.getElementById("bulk-list");
    var summary = document.getElementById("bulk-summary");
    var d = form.dataset;
    var maxBytes = Number(d.maxBytes) || 0;
    var running = false;

    function fmt(template) {
        var args = Array.prototype.slice.call(arguments, 1);
        return template.replace(/\{(\d+)\}/g, function (_, i) { return args[i]; });
    }

    function row(name) {
        var li = document.createElement("li");
        li.className = "list-group-item d-flex justify-content-between align-items-center gap-2";
        var label = document.createElement("span");
        label.className = "text-break";
        label.textContent = name;
        var state = document.createElement("span");
        state.className = "badge text-bg-secondary text-nowrap";
        state.textContent = "…";
        li.appendChild(label);
        li.appendChild(state);
        list.appendChild(li);
        return { li: li, label: label, state: state };
    }

    function mark(r, ok, text, link) {
        r.state.className = "badge text-nowrap " + (ok ? "text-bg-success" : "text-bg-danger");
        r.state.textContent = ok ? d.msgDone : d.msgFailed;
        if (link) {
            var a = document.createElement("a");
            a.href = link;
            a.textContent = r.label.textContent;
            r.label.textContent = "";
            r.label.appendChild(a);
        }
        if (text) {
            var note = document.createElement("div");
            note.className = ok ? "text-muted" : "text-danger";
            note.textContent = text;
            r.label.appendChild(note);
        }
    }

    window.addEventListener("beforeunload", function (e) {
        if (running) { e.preventDefault(); e.returnValue = d.msgLeave; }
    });

    form.addEventListener("submit", async function (e) {
        e.preventDefault();
        var files = Array.prototype.slice.call(input.files || []);
        if (files.length === 0 || running) { if (!running) input.reportValidity(); return; }
        running = true;
        start.disabled = true;
        input.disabled = true;
        list.innerHTML = "";
        box.hidden = false;

        var shared = new FormData(form);
        shared.delete("Files");
        var ok = 0, done = 0;
        var rows = files.map(function (f) { return row(f.name); });

        for (var i = 0; i < files.length; i++) {
            var file = files[i], r = rows[i];
            r.state.textContent = d.msgUploading;
            if (maxBytes && file.size > maxBytes) {
                mark(r, false, d.msgTooBig);
            } else {
                var body = new FormData();
                shared.forEach(function (v, k) { body.append(k, v); });
                body.append("Files", file, file.name);
                try {
                    var res = await fetch(form.action, { method: "POST", body: body, headers: { "Accept": "application/json" }, credentials: "same-origin" });
                    var data = await res.json().catch(function () { return null; });
                    if (res.ok && Array.isArray(data) && data[0]) {
                        var result = data[0];
                        if (result.ok) ok++;
                        mark(r, result.ok, result.ok ? result.title : result.error, result.ok ? "/books/" + result.bookId : null);
                    } else {
                        mark(r, false, (data && data.error) || (res.status === 413 ? d.msgTooBig : d.msgNetwork));
                    }
                } catch (err) {
                    mark(r, false, d.msgNetwork);
                }
            }
            done++;
            bar.style.width = Math.round(done * 100 / files.length) + "%";
            summary.textContent = fmt(d.msgSummary, ok, files.length);
        }

        running = false;
        start.disabled = false;
        input.disabled = false;
        input.value = "";
    });
})();
