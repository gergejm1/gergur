// Runs the drop page's own script against stand-in elements and a stand-in fetch, so what it
// says when the PC cannot be reached and when its key is refused is exercised rather than read.
// Run by DropPageTests: node DropPage.harness.js <script.js>
"use strict";
const fs = require("fs");
const vm = require("vm");
const source = fs.readFileSync(process.argv[2], "utf8");

let failures = 0;
function check(name, ok, got) {
    if (ok) console.log("ok   " + name);
    else { failures++; console.log("FAIL " + name + ": " + got); }
}

function element() {
    return { textContent: "", hidden: false, value: "", children: [], files: [],
        appendChild(c) { this.children.push(c); }, addEventListener() {}, setAttribute() {}, click() {} };
}

// One answer for every load, or a list of them in turn (the poll's next load is tick()).
async function pageWith(fetchAnswer) {
    const els = {};
    const document = {
        hidden: false,
        getElementById: id => els[id] || (els[id] = element()),
        createElement: () => element(),
        addEventListener() {},
    };
    const ctx = {
        document, location: { search: "?k=KEY123" }, URLSearchParams, JSON, Date, Math, Error, Promise,
        encodeURIComponent, setTimeout: () => 0, clearTimeout() {},
        setInterval: f => { els.tick = f; return 0; },
        fetch: () => (Array.isArray(fetchAnswer) ? fetchAnswer.shift() : fetchAnswer)(),
    };
    const settle = async () => { for (let i = 0; i < 8; i++) await new Promise(r => setImmediate(r)); };
    vm.runInNewContext(source, ctx);
    await settle();
    els.next = async () => { els.tick(); await settle(); };
    return els;
}

(async () => {
    // The PC out of reach: fetch rejects, as Safari's "Load failed" does.
    let els = await pageWith(() => Promise.reject(new TypeError("Load failed")));
    check("out of reach says it is still trying", /Still trying/.test(els.empty.textContent), els.empty.textContent);
    check("out of reach never asks to pair again", !/pairing link/i.test(els.empty.textContent) && /No need to pair again/.test(els.empty.textContent), els.empty.textContent);
    check("out of reach says the PC cannot be reached", /Can't reach your PC/.test(els.empty.textContent), els.empty.textContent);

    // The key refused: 403 with a plain text body, as DropServer answers it.
    els = await pageWith(() => Promise.resolve({ ok: false, status: 403, json: () => Promise.reject(new SyntaxError("not json")) }));
    check("a refused key says to open the new pairing link", /Not paired/.test(els.empty.textContent) && /new pairing link/.test(els.empty.textContent), els.empty.textContent);

    // Another refusal: its own words, and no call to pair again.
    els = await pageWith(() => Promise.resolve({ ok: false, status: 500, json: () => Promise.resolve({ error: "drop is full" }) }));
    check("another refusal says what it was", /drop is full/.test(els.empty.textContent) && !/pairing link/i.test(els.empty.textContent), els.empty.textContent);

    // A refusal with no words of its own reads as an error, not a debug string.
    els = await pageWith(() => Promise.resolve({ ok: false, status: 502, json: () => Promise.reject(new SyntaxError("not json")) }));
    check("a bare refusal says the PC answered with an error", /Your PC answered with an error \(502\)/.test(els.empty.textContent), els.empty.textContent);

    // A list already shown: the status line is all there is, and it says the same.
    const item = { id: "a", kind: "text", text: "hello", from: "phone", at: "2026-11-23T10:00:00Z" };
    const listed = () => Promise.resolve({ ok: true, status: 200, json: () => Promise.resolve([item]) });
    els = await pageWith([listed, () => Promise.reject(new TypeError("Load failed"))]);
    check("a list is shown first", els.list.children.length === 1, els.list.children.length);
    await els.next();
    check("with a list shown, out of reach is said on the status line", /Can't reach your PC/.test(els.status.textContent) && !/pairing link/i.test(els.status.textContent), els.status.textContent);
    els = await pageWith([listed, () => Promise.resolve({ ok: false, status: 403, json: () => Promise.reject(new SyntaxError("not json")) })]);
    await els.next();
    check("with a list shown, a refused key says on the status line what to do", /Not paired/.test(els.status.textContent) && /Open the new pairing link/.test(els.status.textContent), els.status.textContent);

    // Answered after a failure: the list, and the ordinary wording back.
    els = await pageWith([() => Promise.reject(new TypeError("Load failed")), () => Promise.resolve({ ok: true, status: 200, json: () => Promise.resolve([]) })]);
    check("the failure was said first", /Still trying/.test(els.empty.textContent), els.empty.textContent);
    await els.next();
    check("an answer after it puts back the empty list's own words", els.empty.textContent === "Nothing here yet.", els.empty.textContent);

    console.log(failures === 0 ? "all passed" : failures + " failed");
    process.exit(failures === 0 ? 0 : 1);
})();
