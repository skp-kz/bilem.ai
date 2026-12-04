using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace Bilem.Agent.Core.Mcp
{
    /// <summary>
    /// «Купил-продал» (#109, specs/buy-sell.md), шаг 1: накладная поставщика в Excel (З-2) → план поступления и реализации.
    /// draft_buy_sell только читает: разбирает файл, ищет поставщика и покупателя по БИН, номенклатуру по паре «номенклатурный номер
    /// + наименование» (правило Арсена: номер другой — новый товар) и показывает сводку для одного подтверждения. В 1С ничего не пишет.
    /// Создание (номенклатура, поступление и реализация без проведения) — следующим шагом; проведение Bilem не делает вообще.
    /// </summary>
    public static class BuySell
    {
        public const string DraftTool = "draft_buy_sell";
        public const int MaxFileBytes = 2560 * 1024; // в base64 с JSON укладывается в 4 МБ запроса (McpHttpServer, CloudChannel)
        public const int MaxLines = 200;
        private const string ItemSet = "Catalog_Номенклатура", UnitSet = "Catalog_КлассификаторЕдиницИзмерения";
        private const int Chunk = 15;

        private static JToken N(string s) => string.IsNullOrWhiteSpace(s) ? JValue.CreateNull() : (JToken)s.Trim();
        private static JToken N(decimal? v) => v == null ? JValue.CreateNull() : (JToken)v.Value;
        private static string Key(string s) => InvoiceCreate.NameKey(s);

        public static JObject MakeDraft(IReadOnlyList<BaseRuntime> all, JObject a)
        {
            var b = Tools.OneBase(all, (string)a["base"]);
            var fileName = ((string)a["file_name"] ?? "").Trim();
            var doc = Z2File.Parse(Decode((string)a["file"], fileName));
            if (doc.Lines.Count > MaxLines) throw new AgentException(Txt.F("BsTooManyLines", doc.Lines.Count, MaxLines));
            var od = b.OData;
            od.Check(CounterpartyCreate.Set);
            od.Check(ItemSet);
            var warnings = new JArray(doc.Warnings);

            // Наша организация — получатель по накладной
            var orgs = od.Rows("Catalog_Организации", new Dictionary<string, string>
            {
                ["$select"] = "Ref_Key,Description,ИдентификационныйНомер", ["$filter"] = "DeletionMark eq false", ["$orderby"] = "Description",
            }).OfType<JObject>().ToList();
            JObject org = orgs.Count == 1 ? orgs[0] : null;
            if (orgs.Count > 1 && !string.IsNullOrEmpty(doc.Recipient))
            {
                var rk = new HashSet<string>(CounterpartySearch.Compacts(doc.Recipient).Where(x => x.Length > 0));
                var hit = orgs.Where(o => CounterpartySearch.Compacts((string)o["Description"]).Any(rk.Contains)).ToList();
                if (hit.Count == 1) org = hit[0];
            }
            if (org == null) warnings.Add(Txt.F("BsWhichOrg", doc.Recipient ?? "—", string.Join("; ", orgs.Select(o => (string)o["Description"]))));
            else if (orgs.Count == 1 && !string.IsNullOrEmpty(doc.Recipient)
                && !CounterpartySearch.Compacts(doc.Recipient).Intersect(CounterpartySearch.Compacts((string)org["Description"])).Any())
                warnings.Add(Txt.F("BsOtherRecipient", doc.Recipient, (string)org["Description"]));

            // Поставщик: по БИН (нет БИН — по названию); не найден — предложим создать
            JObject supplier = null;
            var supplierBy = "bin";
            if (doc.SupplierBin != null) supplier = CounterpartyCreate.ByBin(od, doc.SupplierBin);
            if (supplier == null && !string.IsNullOrEmpty(doc.SupplierName))
            {
                var (same, _) = CounterpartyCreate.Existing(od, doc.SupplierName, null);
                if (same != null && (doc.SupplierBin == null || string.IsNullOrEmpty((string)same["ИдентификационныйКодЛичности"])))
                {
                    supplier = same; supplierBy = "name";
                    warnings.Add(Txt.F("BsSupplierByName", (string)same["Description"]));
                }
            }
            if (supplier == null) warnings.Add(Txt.S("BsSupplierNew"));

            // Покупатель: только по БИН; не найден — не создаём молча, спрашиваем
            var buyer = doc.BuyerBin == null ? null : CounterpartyCreate.ByBin(od, doc.BuyerBin);
            if (doc.BuyerBin != null && buyer == null) warnings.Add(Txt.F("BsBuyerNotFound", doc.BuyerBin));

            // Номенклатура и единицы
            var items = FindItems(od, doc.Lines);
            var units = Units(od);
            var lines = new JArray();
            var newItems = new JArray();
            foreach (var l in doc.Lines)
            {
                items.TryGetValue(l.N, out var m);
                var unit = MatchUnit(units, l.Unit);
                if (unit == null && l.Unit.Length > 0) warnings.Add(Txt.F("BsUnitUnknown", l.N, l.Unit));
                if (m.Item == null)
                {
                    newItems.Add(new JObject { ["n"] = l.N, ["name"] = l.Name, ["code"] = N(l.Code), ["unit"] = N(unit?.Name ?? l.Unit) });
                    if (m.SameName != null) warnings.Add(Txt.F("BsSameNameOtherCode", l.N, l.Name, l.Code, ((string)m.SameName["Артикул"] ?? "").Trim(), ((string)m.SameName["Code"] ?? "").Trim()));
                }
                else if (unit != null && !string.IsNullOrEmpty((string)m.Item["БазоваяЕдиницаИзмерения_Key"]) && (string)m.Item["БазоваяЕдиницаИзмерения_Key"] != unit.Key)
                    warnings.Add(Txt.F("BsUnitDiffers", l.N, l.Unit, units.FirstOrDefault(u => u.Key == (string)m.Item["БазоваяЕдиницаИзмерения_Key"])?.Name ?? "?"));
                lines.Add(new JObject
                {
                    ["n"] = l.N, ["row"] = l.Row, ["name"] = l.Name, ["code"] = N(l.Code), ["unit"] = N(l.Unit),
                    ["quantity"] = N(l.Qty), ["price"] = N(l.Price), ["sum"] = N(l.Sum), ["vat"] = N(l.Vat),
                    ["sale_price"] = N(l.SalePrice), ["sale_sum"] = N(l.SaleSum), ["sale_sum_computed"] = l.SaleSumComputed,
                    ["item"] = m.Item == null ? (JToken)JValue.CreateNull() : new JObject
                        { ["id"] = m.Item["Ref_Key"], ["name"] = m.Item["Description"], ["code"] = N((string)m.Item["Code"]), ["matched_by"] = m.By },
                    ["action"] = m.Item == null ? "create_item" : "use_item",
                });
            }
            if (lines.Any(l => (bool)l["sale_sum_computed"])) warnings.Add(Txt.S("BsSaleComputed"));

            var purchase = doc.Lines.Sum(l => l.Sum ?? 0m);
            var sale = doc.Lines.Sum(l => l.SaleSum ?? 0m);
            return new JObject
            {
                ["status"] = "plan",
                ["base"] = b.Config.Slug,
                ["file"] = new JObject { ["name"] = N(fileName), ["sheet"] = doc.Sheet },
                ["document"] = new JObject
                {
                    ["number"] = N(doc.Number),
                    ["date"] = doc.Date == null ? (JToken)JValue.CreateNull() : doc.Date.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                },
                ["organization"] = org == null ? (JToken)JValue.CreateNull() : new JObject { ["id"] = org["Ref_Key"], ["name"] = org["Description"], ["bin"] = N((string)org["ИдентификационныйНомер"]) },
                ["supplier"] = new JObject
                {
                    ["name"] = N(doc.SupplierName), ["bin"] = N(doc.SupplierBin),
                    ["in_base"] = supplier == null ? (JToken)JValue.CreateNull() : new JObject { ["id"] = supplier["Ref_Key"], ["name"] = supplier["Description"], ["matched_by"] = supplierBy },
                    ["action"] = supplier == null ? "create_counterparty" : "use",
                },
                ["buyer"] = new JObject
                {
                    ["bin"] = N(doc.BuyerBin), ["hint"] = N(doc.BuyerHint),
                    ["in_base"] = buyer == null ? (JToken)JValue.CreateNull() : new JObject { ["id"] = buyer["Ref_Key"], ["name"] = buyer["Description"] },
                    ["action"] = buyer == null ? "ask" : "use",
                },
                ["lines"] = lines,
                ["new_items"] = newItems,
                ["totals"] = new JObject
                {
                    ["lines"] = doc.Lines.Count,
                    ["purchase_sum"] = purchase, ["purchase_vat"] = doc.Lines.Sum(l => l.Vat ?? 0m), ["purchase_total_in_file"] = N(doc.TotalSum),
                    ["sale_sum"] = sale, ["sale_vat_estimate"] = Z2File.R2(sale * Z2File.VatRate / (100 + Z2File.VatRate)), ["sale_total_in_file"] = N(doc.TotalSale),
                    ["margin"] = sale - purchase,
                },
                ["warnings"] = warnings,
                ["written"] = false,
                ["note"] = Txt.S("BsPlanNote"),
            };
        }

        /// <summary>Файл из чата: base64 (можно с префиксом data:…;base64,). Пустой, битый или больше 2,5 МБ — ошибка.</summary>
        internal static byte[] Decode(string b64, string fileName)
        {
            var s = (b64 ?? "").Trim();
            var comma = s.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? s.IndexOf(',') : -1;
            if (comma >= 0) s = s.Substring(comma + 1);
            if (s.Length == 0) throw new AgentException(Txt.S("BsNeedFile"));
            var ext = System.IO.Path.GetExtension(fileName ?? "").ToLowerInvariant();
            if (ext.Length > 0 && ext != ".xlsx" && ext != ".xls" && ext != ".xlsm") throw new AgentException(Txt.F("BsNotExcel", fileName));
            byte[] data;
            try { data = Convert.FromBase64String(s); }
            catch (FormatException) { throw new AgentException(Txt.S("BsBadBase64")); }
            if (data.Length > MaxFileBytes) throw new AgentException(Txt.F("BsFileTooBig", data.Length / 1024, MaxFileBytes / 1024));
            return data;
        }

        internal struct ItemMatch { public JObject Item; public string By; public JObject SameName; }

        /// <summary>
        /// Номенклатура строк: «номенклатурный номер» поставщика ищем в Артикуле (и в Коде) карточки, название должно совпасть.
        /// Номер другой при том же названии — новый товар (у разных поставщиков свои коды), но такой случай показываем.
        /// Нет номера в файле — по одному названию.
        /// </summary>
        internal static Dictionary<int, ItemMatch> FindItems(ODataClient od, IList<Z2File.Line> lines)
        {
            const string sel = "Ref_Key,Code,Description,Артикул,БазоваяЕдиницаИзмерения_Key";
            var byCode = new List<JObject>();
            var codes = lines.Select(l => l.Code).Where(c => !string.IsNullOrWhiteSpace(c)).Distinct().ToList();
            for (var i = 0; i < codes.Count; i += Chunk)
            {
                var part = codes.Skip(i).Take(Chunk).Select(ODataClient.Lit).ToList();
                var f = string.Join(" or ", part.Select(c => $"Артикул eq {c}").Concat(part.Select(c => $"Code eq {c}")));
                byCode.AddRange(od.Rows(ItemSet, new Dictionary<string, string>
                    { ["$select"] = sel, ["$filter"] = $"({f}) and IsFolder eq false and DeletionMark eq false" }).OfType<JObject>());
            }
            var byName = new List<JObject>();
            var names = lines.Select(l => l.Name).Distinct().ToList();
            for (var i = 0; i < names.Count; i += Chunk)
            {
                var f = string.Join(" or ", names.Skip(i).Take(Chunk).Select(n => $"Description eq {ODataClient.Lit(n)}"));
                byName.AddRange(od.Rows(ItemSet, new Dictionary<string, string>
                    { ["$select"] = sel, ["$filter"] = $"({f}) and IsFolder eq false and DeletionMark eq false" }).OfType<JObject>());
            }
            string C(JToken t) => ((string)t ?? "").Trim();
            var res = new Dictionary<int, ItemMatch>();
            foreach (var l in lines)
            {
                var nk = Key(l.Name);
                var code = (l.Code ?? "").Trim();
                if (code.Length > 0)
                {
                    var art = byCode.FirstOrDefault(r => C(r["Артикул"]) == code && Key((string)r["Description"]) == nk);
                    var cod = byCode.FirstOrDefault(r => C(r["Code"]) == code && Key((string)r["Description"]) == nk);
                    var hit = art ?? cod;
                    res[l.N] = hit != null
                        ? new ItemMatch { Item = hit, By = art != null ? "article" : "code" }
                        : new ItemMatch { SameName = byName.FirstOrDefault(r => Key((string)r["Description"]) == nk) };
                }
                else
                {
                    var hit = byName.Where(r => Key((string)r["Description"]) == nk).ToList();
                    res[l.N] = hit.Count == 1 ? new ItemMatch { Item = hit[0], By = "name" } : new ItemMatch();
                }
            }
            return res;
        }

        internal class Unit { public string Key, Name; }

        private static List<Unit> Units(ODataClient od)
        {
            try
            {
                return od.Rows(UnitSet, new Dictionary<string, string> { ["$select"] = "Ref_Key,Description,НаименованиеПолное", ["$filter"] = "DeletionMark eq false" })
                    .OfType<JObject>().SelectMany(r => new[] { (string)r["Description"], (string)r["НаименованиеПолное"] }
                        .Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => new Unit { Key = (string)r["Ref_Key"], Name = s.Trim() })).ToList();
            }
            catch (AgentException) { return new List<Unit>(); }
        }

        /// <summary>Единица из файла ↔ классификатор: без регистра и точки; «компл» = «комплект», «шт» = «штука» (одно — начало другого).</summary>
        internal static Unit MatchUnit(IList<Unit> units, string raw)
        {
            string U(string s) => (s ?? "").Trim().TrimEnd('.').ToLowerInvariant().Replace('ё', 'е');
            var q = U(raw);
            if (q.Length == 0 || units.Count == 0) return null;
            return units.FirstOrDefault(u => U(u.Name) == q)
                ?? units.FirstOrDefault(u => { var n = U(u.Name); return q.Length >= 2 && n.Length >= 2 && (n.StartsWith(q) || q.StartsWith(n)); });
        }
    }
}
