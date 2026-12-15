using System.Globalization;
using System.Text.Json;

namespace Gergur.Shopping;

/// <summary>
/// What a product page says about its product, as read by <see cref="ProductPage.ReadScript"/>.
/// <paramref name="Price"/> is null when the page names no price; <paramref name="Currency"/>
/// is an ISO code or null.
/// </summary>
public sealed record ProductInfo(string Name, decimal? Price, string? Currency, string? Gtin, string? Sku);

/// <summary>
/// Reads the product off a shop's page for the price check (see "Price check" in CLAUDE.md):
/// the schema.org Product most shops publish for search engines (JSON-LD), else, on Amazon
/// (which publishes neither), its own product page (title, price, the UPC or EAN row, the
/// ASIN), else the Open Graph product tags. The page itself only, never a frame.
///
/// It runs in the page's own world, so the page can say what it likes: that costs a wrong
/// product looked up, nothing more. What comes back is cut to clean short values
/// (<see cref="Parse"/>) before anything else sees it.
/// </summary>
public static class ProductPage
{
    /// <summary>The longest a product name is kept.</summary>
    internal const int MaxName = 300;

    /// <summary>
    /// Answers a JSON string {name, price, currency, gtin, sku}, or null when the page shows no
    /// product. Reads at most 40 JSON-LD blocks of at most 200 KB each.
    /// </summary>
    public const string ReadScript = """
        (() => {
          const isProduct = t => (Array.isArray(t) ? t : [t]).some(x => typeof x === "string" && /(^|[/#])Product$/i.test(x));
          const found = [];
          const walk = (node, depth) => {
            if (!node || typeof node !== "object" || depth > 6 || found.length > 0) return;
            if (Array.isArray(node)) { for (const x of node) walk(x, depth + 1); return; }
            if (isProduct(node["@type"])) { found.push(node); return; }
            if (node["@graph"]) walk(node["@graph"], depth + 1);
            if (node.mainEntity) walk(node.mainEntity, depth + 1);
          };
          const blocks = Array.from(document.querySelectorAll('script[type="application/ld+json"]')).slice(0, 40);
          for (const s of blocks) {
            const text = s.textContent || "";
            if (text.length > 200000) continue;
            try { walk(JSON.parse(text), 0); } catch (e) { }
            if (found.length) break;
          }
          const str = v => (typeof v === "string" || typeof v === "number") ? String(v) : null;
          if (found.length) {
            const p = found[0];
            let offer = Array.isArray(p.offers) ? p.offers[0] : p.offers;
            if (offer && Array.isArray(offer.offers)) offer = offer.offers[0] || offer;
            offer = offer && typeof offer === "object" ? offer : {};
            const spec = offer.priceSpecification && !Array.isArray(offer.priceSpecification) ? offer.priceSpecification : {};
            const name = str(p.name) || (p.brand && str(p.brand.name)) || null;
            if (!name) return null;
            return JSON.stringify({
              name: name,
              price: str(offer.price) || str(offer.lowPrice) || str(spec.price),
              currency: str(offer.priceCurrency) || str(spec.priceCurrency),
              gtin: str(p.gtin13) || str(p.gtin12) || str(p.gtin14) || str(p.gtin8) || str(p.gtin),
              sku: str(p.sku) || str(p.mpn)
            });
          }
          const where = (typeof location !== "undefined" && location) ? location : { hostname: "", pathname: "" };
          // Amazon's own stores only, by their country domains (amazon.example.com is not one).
          const amazonCurrencies = { "com": "USD", "ca": "CAD", "com.mx": "MXN", "com.br": "BRL", "co.uk": "GBP", "de": "EUR", "fr": "EUR", "it": "EUR", "es": "EUR", "nl": "EUR", "ie": "EUR", "com.be": "EUR", "se": "SEK", "pl": "PLN", "com.tr": "TRY", "ae": "AED", "sa": "SAR", "in": "INR", "co.jp": "JPY", "com.au": "AUD", "sg": "SGD" };
          // What each currency's prices are shown with, to tell a price shown in another (a
          // visitor abroad) from the store's own.
          const amazonSymbols = { "USD": ["$", "US$"], "CAD": ["$", "CA$", "CDN$", "C$"], "MXN": ["$", "MX$"], "BRL": ["R$"], "GBP": ["\u00A3"], "EUR": ["\u20AC"], "SEK": ["KR"], "PLN": ["Z\u0141"], "TRY": ["TL", "\u20BA"], "AED": ["AED"], "SAR": ["SAR"], "INR": ["\u20B9"], "JPY": ["\u00A5", "\uFFE5"], "AUD": ["$", "A$", "AU$"], "SGD": ["$", "S$"] };
          const amazon = /(^|\.)amazon\.([a-z.]+)$/i.exec(where.hostname || "");
          if (amazon && Object.prototype.hasOwnProperty.call(amazonCurrencies, amazon[2].toLowerCase())) {
            // Anything odd here falls through to the Open Graph tags, never stops the read.
            try {
              const titleEl = document.querySelector("#productTitle");
              const name = titleEl ? (titleEl.textContent || "").trim() : "";
              if (name) {
                const val = sel => { const e = document.querySelector(sel); const v = e ? (e.value || (e.getAttribute && e.getAttribute("value")) || "") : ""; return v ? String(v) : null; };
                // Scoped, and short: a broad .a-offscreen has held style text.
                const txt = sel => { const e = document.querySelector(sel); const t = e ? (e.textContent || "").trim() : ""; return t && t.length <= 40 ? t : null; };
                // The price to pay first; a struck-through list price (.a-text-price) never.
                const shown = txt("#corePriceDisplay_desktop_feature_div .priceToPay .a-offscreen")
                  || txt("#corePrice_feature_div .a-price:not(.a-text-price) .a-offscreen")
                  || txt("#corePrice_desktop .a-price:not(.a-text-price) .a-offscreen");
                const price = val("input#twister-plus-price-data-price") || shown;
                let currency = amazonCurrencies[amazon[2].toLowerCase()];
                const symbol = (shown || "").replace(/[0-9.,\s\u00A0]/g, "").toUpperCase();
                if (symbol && symbol !== currency && (amazonSymbols[currency] || []).indexOf(symbol) < 0)
                  currency = null; // shown in another currency: the price is not the store's own
                // One barcode or none: a row of several (a product's variants) says which only
                // by luck. A hyphenated ISBN-13 is read without its hyphens.
                let gtin = null;
                const rows = Array.from(document.querySelectorAll("#detailBullets_feature_div li, #productDetails_techSpec_section_1 tr, #productDetails_detailBullets_sections1 tr")).slice(0, 80);
                for (const r of rows) {
                  const m = /\b(UPC|EAN|GTIN|ISBN-13)\b(.{0,200})/.exec(r.textContent || "");
                  if (!m) continue;
                  const rest = m[2].replace(/([0-9])[-\u2010]+(?=[0-9])/g, "$1");
                  const runs = Array.from(new Set(rest.match(/[0-9]{8,14}/g) || []));
                  gtin = runs.length === 1 ? runs[0] : null;
                  break;
                }
                const fromPath = /\/(?:dp|gp\/product)\/([A-Z0-9]{10})(?:[/?]|$)/.exec(where.pathname || "");
                return JSON.stringify({
                  name: name,
                  price: price,
                  currency: currency,
                  gtin: gtin,
                  sku: val("input#ASIN") || (fromPath ? fromPath[1] : null)
                });
              }
            } catch (e) { }
          }
          const meta = k => { const m = document.querySelector('meta[property="' + k + '"], meta[name="' + k + '"]'); return m ? m.getAttribute("content") : null; };
          const type = (meta("og:type") || "").toLowerCase();
          const price = meta("product:price:amount") || meta("og:price:amount");
          if (type.indexOf("product") < 0 && !price) return null;
          const title = meta("og:title") || document.title;
          if (!title) return null;
          return JSON.stringify({
            name: title,
            price: price,
            currency: meta("product:price:currency") || meta("og:price:currency"),
            gtin: meta("product:ean") || meta("product:upc") || meta("product:gtin"),
            sku: meta("product:retailer_item_id")
          });
        })()
        """;

    /// <summary>
    /// What <see cref="ReadScript"/> answered, as the engine hands it back (a JSON string
    /// holding JSON, or null), made into clean values: one printable line for the name, a
    /// price that is a positive number, a three-letter currency, digits only for a GTIN of 8
    /// to 14. Null when it is not a product.
    /// </summary>
    public static ProductInfo? Parse(string? engineAnswer)
    {
        if (string.IsNullOrEmpty(engineAnswer) || engineAnswer == "null")
            return null;
        try
        {
            using var outer = JsonDocument.Parse(engineAnswer);
            if (outer.RootElement.ValueKind != JsonValueKind.String)
                return null;
            using var doc = JsonDocument.Parse(outer.RootElement.GetString()!);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;
            string name = Line(Text(root, "name"), MaxName);
            if (name.Length == 0)
                return null;
            return new ProductInfo(name, PriceOf(Text(root, "price")), CurrencyOf(Text(root, "currency")), GtinOf(Text(root, "gtin")), Sku(Text(root, "sku")));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonElement root, string name)
        => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>One printable line, trimmed, cut to <paramref name="max"/>.</summary>
    internal static string Line(string? text, int max)
    {
        string line = new((text ?? "").Select(c => char.IsControl(c) ? ' ' : c)
            .Where(c => char.GetUnicodeCategory(c) != UnicodeCategory.Format).ToArray());
        line = string.Join(' ', line.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return line.Length > max ? line[..max].TrimEnd() : line;
    }

    /// <summary>A price as a shop writes it ("1299.00", "1,299.99", "$12"), or null. Never zero or less.</summary>
    internal static decimal? PriceOf(string? text)
    {
        // A minus sign or a range ("10-20") is not one price.
        if (string.IsNullOrWhiteSpace(text) || text.Contains('-'))
            return null;
        string digits = new(text.Where(c => char.IsAsciiDigit(c) || c is '.' or ',').ToArray());
        // "1,299.99" and "1.299,99": the last separator is the decimal point when two or fewer
        // digits follow it; three digits group thousands ("1,299"). More than three can only
        // be decimals, and only when that is the one separator ("12.9995"). A lone "." before
        // three digits ("19.999") is a decimal to schema.org and a thousand to some shops:
        // no price beats a wrong one in the history.
        int last = Math.Max(digits.LastIndexOf('.'), digits.LastIndexOf(','));
        int after = last >= 0 ? digits.Length - last - 1 : 0;
        int separators = digits.Count(c => c is '.' or ',');
        if (last >= 0 && after > 3 && separators > 1)
            return null;
        if (last >= 0 && after == 3 && separators == 1 && digits[last] == '.')
            return null;
        string whole = digits, cents = "";
        if (last >= 0 && (after is 1 or 2 || after > 3))
        {
            whole = digits[..last];
            cents = digits[(last + 1)..];
        }
        whole = whole.Replace(".", "").Replace(",", "");
        if (whole.Length == 0 && cents.Length == 0)
            return null;
        if (!decimal.TryParse((whole.Length == 0 ? "0" : whole) + (cents.Length > 0 ? "." + cents : ""), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var price))
            return null;
        return price > 0 && price < 10_000_000 ? price : null;
    }

    internal static string? CurrencyOf(string? text)
    {
        string code = (text ?? "").Trim().ToUpperInvariant();
        return code.Length == 3 && code.All(char.IsAsciiLetterUpper) ? code : null;
    }

    internal static string? GtinOf(string? text)
    {
        string digits = (text ?? "").Trim();
        return digits.Length is >= 8 and <= 14 && digits.All(char.IsAsciiDigit) ? digits : null;
    }

    private static string? Sku(string? text)
    {
        string sku = Line(text, 64);
        return sku.Length > 0 ? sku : null;
    }
}
