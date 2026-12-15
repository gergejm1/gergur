// Runs Checkout.LookScript and Checkout.TextsScript against small stand-in pages, so which box
// they would type into, which codes they read off a page and which total they find are exercised
// rather than read. Run by CheckoutCodesTests: node CheckoutScripts.harness.js <look.js> <texts.js>
// Made-up pages only; a real store's checkout is the live test's job.
"use strict";
const fs = require("fs");
const vm = require("vm");
const [lookSource, textsSource] = [2, 3].map(i => fs.readFileSync(process.argv[i], "utf8"));

let failures = 0;
function check(name, actual, expected) {
    const a = JSON.stringify(actual), e = JSON.stringify(expected);
    if (a === e) console.log("ok   " + name);
    else { failures++; console.log("FAIL " + name + ": got " + a + ", wanted " + e); }
}

// ------------------------------------------------------------------ a small DOM
const INLINE = new Set(["SPAN", "B", "STRONG", "EM", "I", "A", "LABEL", "SMALL"]);
class Text {
    constructor(value) { this.nodeValue = value; this.parentElement = null; }
}
class El {
    constructor(tag, attrs, children) {
        this.tagName = tag.toUpperCase();
        this.attrs = Object.assign({}, attrs || {});
        this.childNodes = [];
        this.parentElement = null;
        this.value = this.attrs.value || "";
        for (const c of children || []) {
            const node = typeof c === "string" ? new Text(c) : c;
            node.parentElement = this;
            this.childNodes.push(node);
        }
    }
    get children() { return this.childNodes.filter(c => c instanceof El); }
    get childElementCount() { return this.children.length; }
    get type() { return this.attrs.type || (this.tagName === "INPUT" ? "text" : this.tagName === "BUTTON" ? "submit" : ""); }
    get name() { return this.attrs.name || ""; }
    get id() { return this.attrs.id || ""; }
    get placeholder() { return this.attrs.placeholder || ""; }
    get disabled() { return "disabled" in this.attrs; }
    get readOnly() { return "readonly" in this.attrs; }
    get form() { for (let at = this.parentElement; at; at = at.parentElement) if (at.tagName === "FORM") return at; return null; }
    get textContent() { return this.childNodes.map(c => c instanceof Text ? c.nodeValue : c.textContent).join(""); }
    get innerText() { return this.hidden() ? "" : this.childNodes.map(c => c instanceof Text ? c.nodeValue : c.innerText).join(INLINE.has(this.tagName) ? "" : " "); }
    hidden() { for (let at = this; at; at = at.parentElement) if ("hidden" in at.attrs) return true; return false; }
    getAttribute(n) { return n in this.attrs ? this.attrs[n] : null; }
    getClientRects() { return this.hidden() ? [] : [{}]; }
    descendants() { return this.children.flatMap(c => [c, ...c.descendants()]); }
    matches(selector) {
        return selector.split(",").some(part => {
            const m = /^\s*([a-z]*)((?:\[[\w-]+(?:="[^"]*")?\])*)\s*$/i.exec(part);
            if (!m) throw new Error("the stand-in does not know the selector " + part);
            if (m[1] && m[1].toUpperCase() !== this.tagName) return false;
            for (const a of m[2].matchAll(/\[([\w-]+)(?:="([^"]*)")?\]/g)) {
                const have = a[1] === "type" ? this.type : this.getAttribute(a[1]);
                if (have === null || (a[2] !== undefined && have !== a[2])) return false;
            }
            return !!(m[1] || m[2]);
        });
    }
    querySelectorAll(s) { return this.descendants().filter(e => e.matches(s)); }
    querySelector(s) { return this.querySelectorAll(s)[0] || null; }
    closest(s) { for (let at = this; at; at = at.parentElement) if (at.matches(s)) return at; return null; }
}
const h = (tag, attrs, ...children) => new El(tag, attrs, children);

function run(source, body) {
    const html = h("html", {}, body);
    const document = {
        body, documentElement: html,
        querySelectorAll: s => body.querySelectorAll(s),
        querySelector: s => body.querySelector(s),
        createTreeWalker: root => {
            const texts = [];
            (function walk(el) { for (const c of el.childNodes) c instanceof Text ? texts.push(c) : walk(c); })(root);
            let i = 0;
            return { nextNode: () => texts[i++] || null };
        },
    };
    const ctx = {
        document, JSON, Set, Array, Object, performance: { now: () => 0 },
        NodeFilter: { SHOW_TEXT: 4 }, CSS: { escape: s => s },
        getComputedStyle: el => ({ visibility: "visible", display: INLINE.has(el.tagName) ? "inline" : "block" }),
    };
    return JSON.parse(vm.runInNewContext(source, ctx));
}
const look = body => run(lookSource, body);
const codesOn = body => run(textsSource, body).codes;

// A cart like a big store's: menus saying "total" hundreds of times before the summary.
const menus = () => h("nav", {}, ...Array.from({ length: 400 }, (_, i) => h("div", {}, h("a", { href: "/c/" + i }, "Category " + i + " total deals"))));
const summary = (heading, extra) => h("div", { class: "summary" },
    h("div", { class: "promo" }, h("div", {}, heading), h("div", {}, h("input", { class: "form-text" }), h("button", { type: "button" }, "Apply"))),
    extra || h("div", {}),
    h("div", {}, h("span", {}, "Est. Total"), " ", h("span", {}, "$500.00")));

// ------------------------------------------------------------------ which box
{
    const r = look(h("body", {}, menus(), summary("Enter Promo Code")));
    check("an unnamed box under Enter Promo Code is the code box", r.box, true);
    check("with its own Apply", r.apply, true);
    check("the total is found past hundreds of menu lines that say total", r.total, "$500.00");
}
check("an unnamed box under Gift card is never the code box",
    look(h("body", {}, summary("Gift card"))).box, false);
check("nor one under Redeem a voucher or store credit",
    look(h("body", {}, summary("Redeem a voucher or store credit"))).box, false);
check("nor one under Promo code with a gift card box beside it",
    look(h("body", {}, h("div", {}, h("div", {}, "Promo code"), h("div", {}, h("input", {}), h("input", { name: "giftCard" }), h("button", { type: "button" }, "Apply"))))).box, false);
check("nor a box named a gift card under a Promo code heading",
    look(h("body", {}, h("div", {}, h("div", {}, "Promo code"), h("div", {}, h("input", { name: "giftCardNumber" }), h("button", { type: "button" }, "Apply"))))).box, false);
check("nor an email box under Get a discount code by email",
    look(h("body", {}, h("div", {}, h("div", {}, "Get a discount code by email"), h("input", { type: "email" }), h("button", { type: "button" }, "Sign up")))).box, false);
{
    const r = look(h("body", {}, h("div", {}, h("div", {}, "Sign up and get a discount code"), h("div", {}, h("input", {}), h("button", { type: "button" }, "Sign up")))));
    check("a newsletter box read as a code box has no Apply, so nothing is typed", [r.box, r.apply], [true, false]);
}
check("words further than three levels up do not name a box",
    look(h("body", {}, h("div", {}, h("div", {}, "Promo code"), h("div", {}, h("div", {}, h("div", {}, h("input", {}), h("button", { type: "button" }, "Apply"))))))).box, false);
check("a long block of words over a box does not name it",
    look(h("body", {}, h("div", {}, h("p", {}, "Promo code " + "lorem ipsum ".repeat(20)), h("input", {}), h("button", { type: "button" }, "Apply")))).box, false);
{
    const r = look(h("body", {}, h("div", {}, h("input", { name: "promoCode", value: "PERSON5" }), h("button", { type: "button" }, "Apply")), h("div", {}, "Order total $95.00")));
    check("a box with a code in it says so, and what it is", [r.box, r.filled, r.value, r.total], [true, true, "PERSON5", "$95.00"]);
}

// ------------------------------------------------------------------ codes the page prints
check("promo code BFF36 is read off the page", codesOn(h("body", {}, h("p", {}, "+ $70 off w/ promo code BFF36, limited offer"))), ["BFF36"]);
check("Promo code: GPC40OFF1", codesOn(h("body", {}, h("p", {}, "Promo code: GPC40OFF1"))), ["GPC40OFF1"]);
check("use code SAVE10 at checkout", codesOn(h("body", {}, h("p", {}, "Use code SAVE10 at checkout for 10% off"))), ["SAVE10"]);
check("a code in capitals of six or more without a digit", codesOn(h("body", {}, h("p", {}, "Use code HOLIDAY for 10% off"))), ["HOLIDAY"]);
check("promo code is required: no code", codesOn(h("body", {}, h("p", {}, "A promo code is required"))), []);
check("use code here: no code", codesOn(h("body", {}, h("p", {}, "Use code here"))), []);
check("Enter promo code OPTIONAL: no code", codesOn(h("body", {}, h("p", {}, "Enter promo code OPTIONAL"))), []);
check("Promo CodeAPPLY run together: no code", codesOn(h("body", {}, h("div", {}, h("span", {}, "Promo Code"), h("button", {}, "APPLY")))), []);
check("a short capital word is no code", codesOn(h("body", {}, h("p", {}, "Use code SALE now"))), []);
check("a plain word is no code", codesOn(h("body", {}, h("p", {}, "Enter the promo code below"))), []);
check("a hidden code is not read", codesOn(h("body", {}, h("p", { hidden: "" }, "promo code SECRET99"))), []);
check("each code once, eight at most",
    codesOn(h("body", {}, ...Array.from({ length: 12 }, (_, i) => h("p", {}, "promo code CODE" + (i % 10) + "X")))).length, 8);
check("a code past many menus is read",
    codesOn(h("body", {}, menus(), h("p", {}, "+ $40 off w/ promo code GPC40OFF1"))), ["GPC40OFF1"]);

console.log(failures === 0 ? "all passed" : failures + " failed");
process.exit(failures === 0 ? 0 : 1);
