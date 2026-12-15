namespace Gergur.App;

/// <summary>
/// The page the phone loads. Served by <see cref="DropServer"/> and deliberately
/// self-contained: no fonts, scripts or styles fetched from anywhere, so it works on a
/// network with no internet and nothing about it leaves the machine.
///
/// Add it to the iPhone home screen and it opens full screen with its own icon, which
/// is as close to an app as this needs to be. It carries the pairing key in its own url,
/// so every request it makes reuses that rather than storing a second copy.
/// </summary>
internal static class DropPage
{
    /// <summary>
    /// Escapes text destined for the page. Everything here originates locally, but the
    /// habit is cheap and the alternative is remembering which strings are safe.
    /// </summary>
    internal static string Escape(string value)
        => value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")
                .Replace("\"", "&quot;").Replace("'", "&#39;");

    /// <summary>
    /// The page a share-sheet Shortcut lands on. It flashes briefly, so it says what
    /// happened in one line and nothing else.
    /// </summary>
    /// <param name="good">
    /// False turns the tick into a warning. A page that says something went wrong under
    /// a green tick is worse than no page.
    /// </param>
    public static string Result(string title, string detail, bool good = true) => """
        <!doctype html>
        <html lang="en"><head><meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <title>__TITLE__</title>
        <style>
          :root { color-scheme: dark; }
          body { margin:0; height:100vh; display:grid; place-items:center; text-align:center;
                 background:#160a0e; color:#f8eced;
                 font:400 17px/1.5 -apple-system,"Segoe UI",system-ui,sans-serif; }
          .tick { width:64px; height:64px; border-radius:50%; background:__ACCENT__; margin:0 auto 1.25rem;
                  display:grid; place-items:center; font-size:32px; color:#fff; }
          h1 { font-size:1.35rem; margin:0 0 .35rem; font-weight:600; }
          p { margin:0; color:#ac8c94; }
        </style></head>
        <body><div><div class="tick">__GLYPH__</div><h1>__TITLE__</h1><p>__DETAIL__</p></div></body></html>
        """
        // Both of these are chosen here, never passed in, so neither is a way into the markup.
        .Replace("__ACCENT__", good ? "#dc143c" : "#c07a2c")
        .Replace("__GLYPH__", good ? "&#10003;" : "&#33;")
        .Replace("__TITLE__", Escape(title))
        .Replace("__DETAIL__", Escape(detail));

    /// <summary>
    /// How to build the share-sheet Shortcut by hand. An iCloud shortcut link cannot be
    /// generated from here, so this gives the exact url to paste and the handful of taps
    /// around it, on the phone where you are doing them.
    /// </summary>
    public static string Setup(string key, string? address, int port)
    {
        // No address means no adapter worth naming and no Host header to fall back on.
        // Printing "your-pc-ip" as though it were one, with a Copy button beside it,
        // sends you to Shortcuts with an address that cannot work and nothing to say why.
        if (string.IsNullOrWhiteSpace(address))
        {
            return Result(
                "Cannot tell what this PC's address is",
                "Check both devices are on the same Wi-Fi, then open this page again.",
                good: false);
        }

        string url = $"http://{address}:{port}/share?k={key}&text=";
        string upload = $"http://{address}:{port}/upload?k={key}";
        return """
            <!doctype html>
            <html lang="en"><head><meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1, viewport-fit=cover">
            <meta name="apple-mobile-web-app-capable" content="yes">
            <title>Send from any app</title>
            <style>
              :root { color-scheme: dark; }
              * { box-sizing:border-box; }
              body { margin:0; background:#160a0e; color:#f8eced;
                     font:400 16px/1.6 -apple-system,"Segoe UI",system-ui,sans-serif;
                     padding: env(safe-area-inset-top) 16px env(safe-area-inset-bottom); }
              h1 { font-size:1.3rem; margin:1.25rem 0 .25rem; }
              .lead { color:#ac8c94; margin:0 0 1.25rem; }
              ol { padding-left:1.2rem; margin:0 0 1.5rem; }
              li { margin-bottom:.85rem; }
              code { background:#30141c; border:1px solid #5c2a38; border-radius:6px;
                     padding:.1rem .35rem; font-size:.85rem; }
              .url { background:#30141c; border:1px solid #5c2a38; border-radius:10px;
                     padding:12px; word-break:break-all; font-size:.85rem; margin-bottom:.6rem; }
              button { background:#dc143c; color:#fff; border:0; border-radius:10px;
                       padding:12px 16px; font:600 15px/1 inherit; width:100%; min-height:48px; }
              a { color:#ff8fa3; }
              .note { color: #9c8288; font-size:.85rem; margin-top:1.5rem; }
            </style></head>
            <body>
            <h1>Send from any app</h1>
            <p class="lead">Adds Gergur to the iPhone share sheet, so you can send a page or a
            note without opening this first.</p>

            <div class="url" id="url">__URL__</div>
            <button id="copy">Copy the address</button>

            <ol>
              <li>Open <strong>Shortcuts</strong>, tap <strong>+</strong> to make a new one.</li>
              <li>Add the action <strong>Get Contents of URL</strong>.</li>
              <li>Paste the address above into its URL field.</li>
              <li>With the cursor still at the end, tap <strong>Shortcut Input</strong> on the
                  keyboard bar so it sits right after <code>text=</code>.</li>
              <li>Open the shortcut's settings and turn on <strong>Show in Share Sheet</strong>.</li>
              <li>Set it to accept <strong>Text</strong> and <strong>URLs</strong>.</li>
              <li>Name it <strong>Send to Gergur</strong>.</li>
            </ol>

            <p>Now Share from Safari or Notes, pick <strong>Send to Gergur</strong>, and it
            lands on your PC.</p>

            <h1>Photos need their own one</h1>
            <p class="lead">That shortcut sends text, so sharing a photo with it gives you the
            photo's name and not the photo. This one sends the picture itself.</p>

            <div class="url" id="upload">__UPLOAD__</div>
            <button id="copyupload">Copy the address</button>

            <ol>
              <li>Make a second shortcut, again with <strong>Get Contents of URL</strong>.</li>
              <li>Paste this address into its URL field. Nothing goes on the end this time.</li>
              <li>Tap the arrow to expand the action, and set <strong>Method</strong> to
                  <strong>POST</strong>.</li>
              <li>Set <strong>Request Body</strong> to <strong>File</strong>.</li>
              <li>Tap the file field and choose <strong>Shortcut Input</strong>.</li>
              <li>In its settings, turn on <strong>Show in Share Sheet</strong> and set it to
                  accept <strong>Images</strong> and <strong>Files</strong>.</li>
              <li>Name it <strong>Send photo to Gergur</strong>.</li>
            </ol>

            <p>Photos arrive named for what they are and when they landed, because the share
            sheet does not hand the shortcut a filename to pass on.</p>
            <p><a href="__HOME__">Back to the drop</a></p>
            <p class="note">The address contains your pairing key, so treat it like a password.
            Anyone who has it can send to this PC while both are on your Wi-Fi.</p>

            <script>
            // navigator.clipboard exists only in a secure context, and this page is
            // served over plain http on a LAN address, so on the phone it is simply not
            // there. Saying "Copied" anyway sent people to Shortcuts to paste whatever
            // was on the clipboard before, then debug a shortcut that never had the url.
            // Both copy buttons share this: the second address is the one photos go to.
            // The elements are passed in rather than looked up from an id argument, so
            // every id this page binds to is still written out where it can be checked
            // against the markup.
            function wireCopy(button, block) {
              button.addEventListener("click", function () {
              var ok = function () { button.textContent = "Copied"; };
              var no = function () { button.textContent = "Select the address above and copy it"; };

              var select = function () {
                var range = document.createRange();
                range.selectNodeContents(block);
                var selection = window.getSelection();
                selection.removeAllRanges();
                selection.addRange(range);
                return range;
              };

              if (navigator.clipboard && window.isSecureContext) {
                navigator.clipboard.writeText(block.textContent).then(ok, function () { select(); no(); });
                return;
              }
              // The old way still works outside a secure context on iOS Safari.
              select();
              var copied = false;
              try { copied = document.execCommand("copy"); } catch (e) { copied = false; }
              if (copied) { ok(); } else { no(); }
              });
            }

            wireCopy(document.getElementById("copy"), document.getElementById("url"));
            wireCopy(document.getElementById("copyupload"), document.getElementById("upload"));
            </script>
            </body></html>
            """
            .Replace("__URL__", Escape(url))
            .Replace("__UPLOAD__", Escape(upload))
            .Replace("__HOME__", Escape($"/?k={key}"));
    }

    public const string Html = """
        <!doctype html>
        <html lang="en">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1, viewport-fit=cover">
        <meta name="apple-mobile-web-app-capable" content="yes">
        <meta name="apple-mobile-web-app-status-bar-style" content="black-translucent">
        <meta name="apple-mobile-web-app-title" content="Gergur Drop">
        <meta name="theme-color" content="#160a0e">
        <title>Gergur Drop</title>
        <style>
          :root { color-scheme: dark; }
          * { box-sizing: border-box; -webkit-tap-highlight-color: transparent; }
          body {
            margin: 0; background: #160a0e; color: #f8eced;
            font: 400 16px/1.5 -apple-system, "Segoe UI", system-ui, sans-serif;
            padding: env(safe-area-inset-top) 0 env(safe-area-inset-bottom);
          }
          header {
            padding: 14px 16px; background: #251016; position: sticky; top: 0;
            border-bottom: 1px solid #5c2a38; display: flex; align-items: center; gap: 10px;
          }
          header h1 { font-size: 17px; margin: 0; font-weight: 600; flex: 1; }
          #status { font-size: 13px; color: #ac8c94; }
          .compose { padding: 12px 16px; display: flex; gap: 8px; align-items: flex-end; }
          textarea {
            flex: 1; background: #30141c; color: #f8eced; border: 1px solid #5c2a38;
            border-radius: 10px; padding: 10px 12px; font: inherit; resize: none; min-height: 44px;
          }
          button {
            background: #dc143c; color: #fff; border: 0; border-radius: 10px;
            padding: 12px 16px; font: 600 15px/1 inherit; min-height: 44px;
          }
          button:disabled { opacity: .5; }
          .file { padding: 0 16px 12px; }
          .file label {
            display: block; text-align: center; padding: 12px; border: 1px dashed #5c2a38;
            border-radius: 10px; color: #ac8c94; font-size: 15px;
          }
          .file input { display: none; }
          ul { list-style: none; margin: 0; padding: 0 16px 24px; }
          li { border-top: 1px solid #38222a; padding: 12px 0; display: flex; gap: 10px; }
          .who { font-size: 12px; color: #9c8288; min-width: 44px; padding-top: 2px; }
          .body { flex: 1; min-width: 0; }
          .body a { color: #ff8fa3; word-break: break-all; }
          .msg { white-space: pre-wrap; word-break: break-word; }
          .meta { font-size: 12px; color: #9c8288; margin-top: 2px; }
          .empty { color: #9c8288; text-align: center; padding: 40px 16px; }
          .setup { display: block; text-align: center; color: #ff8fa3; font-size: 15px;
            padding: 10px; text-decoration: none; }
        </style>
        </head>
        <body>
        <header><h1>Gergur Drop</h1><span id="status"></span></header>

        <div class="compose">
          <textarea id="text" rows="1" placeholder="Send a message or link" enterkeyhint="send"></textarea>
          <button id="send">Send</button>
        </div>
        <div class="file">
          <label for="pick" id="picklabel">Choose a photo or file</label>
          <input id="pick" type="file" multiple>
        </div>

        <div class="file"><a class="setup" id="setup">Send from any app instead</a></div>

        <ul id="list"></ul>
        <div class="empty" id="empty" hidden>Nothing here yet.</div>

        <script>
        // The key travels in this page's own url; reuse it rather than keeping a copy.
        var KEY = new URLSearchParams(location.search).get("k") || "";
        var list = document.getElementById("list");
        var empty = document.getElementById("empty");
        var status = document.getElementById("status");

        // The pending timer is cleared first: without that a second message inherits the
        // first one's countdown and can vanish almost immediately.
        var sayTimer = null;
        function say(text, hold) {
          status.textContent = text;
          if (sayTimer) { clearTimeout(sayTimer); sayTimer = null; }
          if (text) sayTimer = setTimeout(function () { status.textContent = ""; }, hold || 2500);
        }
        function url(path) { return path + (path.indexOf("?") < 0 ? "?" : "&") + "k=" + encodeURIComponent(KEY); }

        function when(iso) {
          var d = new Date(iso), now = new Date();
          var t = d.toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" });
          return d.toDateString() === now.toDateString() ? t : d.toLocaleDateString() + " " + t;
        }

        function size(n) {
          if (n >= 1048576) return (n / 1048576).toFixed(1) + " MB";
          if (n >= 1024) return Math.round(n / 1024) + " KB";
          return n + " B";
        }

        function render(items) {
          list.textContent = "";
          // Put the ordinary wording back: the error path in refresh() rewrites it.
          empty.textContent = "Nothing here yet.";
          empty.hidden = items.length > 0;
          items.forEach(function (item) {
            var li = document.createElement("li");
            var who = document.createElement("div");
            who.className = "who";
            who.textContent = item.from === "phone" ? "phone" : "PC";
            var body = document.createElement("div");
            body.className = "body";

            if (item.kind === "file") {
              var a = document.createElement("a");
              a.href = url("/file/" + encodeURIComponent(item.id));
              a.textContent = item.text;
              a.setAttribute("download", item.text);
              body.appendChild(a);
              var meta = document.createElement("div");
              meta.className = "meta";
              meta.textContent = size(item.size) + "  ·  " + when(item.at);
              body.appendChild(meta);
            } else if (item.kind === "link") {
              var link = document.createElement("a");
              link.href = item.text;
              link.textContent = item.text;
              link.rel = "noreferrer";
              body.appendChild(link);
              var lm = document.createElement("div");
              lm.className = "meta";
              lm.textContent = when(item.at);
              body.appendChild(lm);
            } else {
              var p = document.createElement("div");
              p.className = "msg";
              p.textContent = item.text;
              body.appendChild(p);
              var tm = document.createElement("div");
              tm.className = "meta";
              tm.textContent = when(item.at);
              body.appendChild(tm);
            }
            li.appendChild(who);
            li.appendChild(body);
            list.appendChild(li);
          });
        }

        function refresh() {
          // A 403 rendered as an empty list, so a wrong or stale key looked exactly like
          // a drop with nothing in it.
          return fetch(url("/items"), { cache: "no-store" })
            .then(ok)
            .then(function (r) { return r.json(); })
            .then(render)
            .catch(function (err) {
              // Only a refusal of the key means pairing again. Anything else is the PC out
              // of reach (asleep, Gergur closed, the phone off its Wi-Fi), and this page tries
              // again every few seconds by itself: saying "reopen from the pairing link" then
              // had the person pair again every time the connection dropped.
              var unpaired = err.status === 403;
              var why = unpaired ? "Not paired: this link's key was replaced"
                : err.status ? (/^refused \(/.test(err.message) ? "Your PC answered with an error (" + err.status + ")" : err.message)
                : "Can't reach your PC right now";
              // With a list already shown the status line is all there is to read, so a key
              // that was replaced says what to do there too.
              say(unpaired ? why + ". Open the new pairing link from Gergur." : why, 3500);
              // The status line clears itself after a couple of seconds, and the list is
              // hidden until a render happens, so without this the first failed load
              // leaves a blank page with nothing on it at all.
              if (list.children.length === 0) {
                empty.textContent = unpaired ? why + ". Open the new pairing link from Gergur."
                  : why + ". Still trying: keep this page open, or open it again later. No need to pair again.";
                empty.hidden = false;
              }
            });
        }

        // fetch only rejects on a network failure, so without this every refusal the
        // server sends (empty, too large, incomplete) rendered as "sent" and the photo
        // got deleted off the phone in the belief it had arrived.
        function ok(r) {
          if (r.ok) return r;
          return r.json().catch(function () { return {}; }).then(function (body) {
            var e = new Error(body.error || ("refused (" + r.status + ")"));
            e.status = r.status;
            throw e;
          });
        }

        document.getElementById("send").addEventListener("click", function () {
          var box = document.getElementById("text");
          var text = box.value.trim();
          if (!text) return;
          fetch(url("/send"), {
            method: "POST",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify({ text: text })
          }).then(ok)
            .then(function () { box.value = ""; say("sent"); return refresh(); })
            .catch(function (err) { say(err.message || "failed", 6000); });
        });

        document.getElementById("pick").addEventListener("change", function (e) {
          var files = Array.prototype.slice.call(e.target.files || []);
          if (!files.length) return;
          var label = document.getElementById("picklabel");
          var done = 0;
          label.textContent = "Sending 0 of " + files.length;
          // Posted as the raw body with the name in the query, so there is no multipart
          // parser on the other end to get wrong.
          // Every file is attempted, even after one fails. Aborting the chain left the
          // rest of a multi-photo send silently unsent, with only the failing name shown.
          var failures = [];
          files.reduce(function (chain, file) {
            return chain.then(function () {
              return fetch(url("/upload") + "&name=" + encodeURIComponent(file.name), {
                method: "POST", body: file
              }).then(ok)
                .then(function () { label.textContent = "Sending " + (++done) + " of " + files.length; })
                .catch(function (err) { failures.push(file.name + ": " + (err.message || "failed")); });
            });
          }, Promise.resolve())
            .then(function () {
              label.textContent = "Choose a photo or file";
              if (failures.length === 0) { say("sent"); }
              else if (failures.length === 1) { say(failures[0], 6000); }
              else { say(done + " sent, " + failures.length + " failed: " + failures.join("; "), 8000); }
              return refresh();
            });
          e.target.value = "";
        });

        // The key travels with every link on this page, never as a second stored copy.
        document.getElementById("setup").href = url("/setup");

        refresh();
        setInterval(refresh, 4000);
        document.addEventListener("visibilitychange", function () { if (!document.hidden) refresh(); });
        </script>
        </body>
        </html>
        """;
}
