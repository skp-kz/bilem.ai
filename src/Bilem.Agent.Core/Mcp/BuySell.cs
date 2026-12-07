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

            // Черновик для create_buy_sell: запись включена, есть организация и поставщик, у каждой строки количество и сумма
            JToken draftId = JValue.CreateNull(), expires = JValue.CreateNull();
            var canSale = buyer != null && doc.Lines.All(l => l.SaleSum > 0 || l.SalePrice > 0);
            var blockers = new JArray();
            if (!Enabled(b.Config)) blockers.Add(Txt.F("BsWriteOff", b.Config.Slug));
            if (org == null) blockers.Add(Txt.S("BsNeedOrg"));
            if (supplier == null) blockers.Add(Txt.S("BsNeedSupplier"));
            if (doc.Lines.Any(l => !(l.Qty > 0) || !(l.Sum > 0))) blockers.Add(Txt.S("BsNeedAmounts"));
            if (blockers.Count == 0)
            {
                var plan = new JObject
                {
                    ["org"] = org["Ref_Key"], ["supplier"] = supplier["Ref_Key"], ["supplier_name"] = supplier["Description"],
                    ["buyer"] = canSale ? buyer["Ref_Key"] : JValue.CreateNull(), ["buyer_name"] = canSale ? buyer["Description"] : JValue.CreateNull(),
                    ["number"] = N(doc.Number),
                    ["date"] = doc.Date == null ? (JToken)JValue.CreateNull() : doc.Date.Value.ToString("yyyy-MM-ddT00:00:00", CultureInfo.InvariantCulture),
                    ["lines"] = new JArray(doc.Lines.Select(l =>
                    {
                        items.TryGetValue(l.N, out var m);
                        return new JObject
                        {
                            ["n"] = l.N, ["name"] = l.Name, ["code"] = N(l.Code), ["unit"] = N(MatchUnit(units, l.Unit)?.Key),
                            ["item"] = m.Item == null ? JValue.CreateNull() : m.Item["Ref_Key"],
                            ["qty"] = l.Qty, ["sum"] = l.Sum, ["sale_sum"] = l.SaleSum ?? (l.SalePrice == null ? (decimal?)null : Z2File.R2(l.SalePrice.Value * l.Qty.Value)),
                        };
                    })),
                };
                var d = InvoiceCreate.Save(b.Config.Slug, InvoiceCreate.OwnerOf(McpCaller.Current), plan, (string)supplier["Description"], purchase, "bs-");
                d.Kind = InvoiceCreate.KindBuySell;
                draftId = d.Id;
                expires = d.CreatedUtc.Add(InvoiceCreate.DraftTtl).ToLocalTime().ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);
                if (!canSale) warnings.Add(Txt.S("BsOnlyReceipt"));
            }

            return new JObject
            {
                ["status"] = "plan",
                ["draft_id"] = draftId,
                ["expires_at"] = expires,
                ["will_create"] = new JObject
                {
                    ["new_items"] = newItems.Count, ["receipt"] = blockers.Count == 0, ["sale"] = blockers.Count == 0 && canSale,
                },
                ["cannot_create"] = blockers,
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
                ["note"] = Txt.S(blockers.Count == 0 ? "BsPlanNoteReady" : "BsPlanNote"),
            };
        }

        // ---------- create_buy_sell ----------

        public const string CreateTool = "create_buy_sell";
        public const string ItemFullName = "Справочник.Номенклатура", ReceiptFullName = "Документ.ПоступлениеТоваровУслуг", SaleFullName = "Документ.РеализацияТоваровУслуг";
        private const string ReceiptSet = "Document_ПоступлениеТоваровУслуг", SaleSet = "Document_РеализацияТоваровУслуг";
        private const string OpPurchase = "ПокупкаКомисия", OpSale = "ПродажаКомиссия"; // так в БП КЗ 3.0 (опечатка в «Комисия» — типовая)

        public static bool IsTool(string name) => name == CreateTool;

        /// <summary>Запись поступления и номенклатуры включена «Доступом» (реализация — отдельно, SaleEnabled).</summary>
        public static bool Enabled(BaseConfig b) => b?.Write != null && b.Write.Contains(ReceiptFullName) && b.Write.Contains(ItemFullName);
        public static bool SaleEnabled(BaseConfig b) => b?.Write != null && b.Write.Contains(SaleFullName);

        private static bool Empty(string k) => string.IsNullOrEmpty(k) || k == InvoiceCreate.EmptyKey;
        private static string G(string k) => $"guid'{k}'";

        /// <summary>Последний документ с непустыми «Товарами» (у последних бывают только услуги) — образец счетов учёта и склада.</summary>
        private static JObject Last(ODataClient od, string set, string filter)
        {
            var q = new Dictionary<string, string> { ["$filter"] = filter + " and DeletionMark eq false", ["$orderby"] = "Date desc", ["$top"] = "20" };
            return od.Rows(set, q).OfType<JObject>().FirstOrDefault(x => ((JArray)x["Товары"])?.Count > 0);
        }

        private static JObject One(ODataClient od, string set, string key) =>
            Empty(key) ? null : od.Rows(set, new Dictionary<string, string> { ["$filter"] = $"Ref_Key eq {G(key)}", ["$top"] = "1" }).OfType<JObject>().FirstOrDefault();

        /// <summary>Договор организации с контрагентом нужного вида: основной, единственный или из образца; нет — пусто (бухгалтер выберет при проведении).</summary>
        private static string Contract(ODataClient od, string cp, string org, string kind, string fromTemplate)
        {
            var rows = od.Rows("Catalog_ДоговорыКонтрагентов", new Dictionary<string, string>
            {
                ["$select"] = "Ref_Key,ВидДоговора", ["$filter"] = $"Owner_Key eq {G(cp)} and Организация_Key eq {G(org)} and IsFolder eq false and DeletionMark eq false",
            }).OfType<JObject>().Where(c => (string)c["ВидДоговора"] == kind).Select(c => (string)c["Ref_Key"]).ToList();
            var main = (string)One(od, CounterpartyCreate.Set, cp)?["ОсновнойДоговорКонтрагента_Key"];
            if (rows.Contains(main)) return main;
            if (rows.Contains(fromTemplate)) return fromTemplate;
            return rows.Count == 1 ? rows[0] : null;
        }

        private static void Copy(JObject from, JObject to, params string[] fields)
        {
            if (from == null) return;
            foreach (var f in fields) if (from[f] != null && from[f].Type != JTokenType.Null) to[f] = from[f];
        }

        /// <summary>Субконто строки образца — только стандартных типов (недоступные OData не принимает); номенклатура — товар строки.</summary>
        private static void CopySubconto(JObject from, JObject to, string itemKey)
        {
            if (from == null) return;
            foreach (var p in from.Properties().Where(p => p.Name.StartsWith("Субконто", StringComparison.Ordinal) && p.Name.EndsWith("_Type", StringComparison.Ordinal)))
            {
                var name = p.Name.Substring(0, p.Name.Length - 5);
                var type = (string)p.Value ?? "";
                if (!type.StartsWith("StandardODATA.", StringComparison.Ordinal) || type == "StandardODATA.Undefined") continue;
                to[p.Name] = type;
                to[name] = type == "StandardODATA.Catalog_Номенклатура" ? itemKey : from[name];
            }
        }

        private static JObject Post(ODataClient od, string set, JObject body, string slug, string kind, string title, string draftId, List<JObject> done)
        {
            var r = od.Send("POST", $"{od.BaseUrl}/{set}?$format=json", body.ToString(Newtonsoft.Json.Formatting.None));
            if (!r.Ok)
            {
                var why = ODataClient.WriteErrorText(r.Code, r.Body, title);
                Audit.Write(Audit.CreateFailed, slug, kind, title, null, null, extra: new JObject { ["draft_id"] = draftId, ["http"] = r.Code, ["error"] = why, ["body"] = ODataClient.BodyForLog(r.Body) });
                throw new AgentException(Txt.F("BsCreateFailed", title, r.Code, why, done.Count == 0 ? "—" : string.Join("; ", done.Select(d => (string)d["title"]))),
                    Txt.S("BsHintPartly"));
            }
            var doc = JObject.Parse(r.Body);
            // Bilem не проводит: POST без ?post=true записывает документ не проведённым — проверяем по ответу 1С
            if ((bool?)doc["Posted"] == true) throw new AgentException(Txt.F("BsPostedUnexpected", title));
            Audit.Write(Audit.Create, slug, kind, title, null, null,
                extra: new JObject { ["draft_id"] = draftId, ["ref"] = doc["Ref_Key"], ["number"] = doc["Number"] ?? doc["Code"], ["posted"] = false });
            return doc;
        }

        public static JObject Create(IReadOnlyList<BaseRuntime> all, JObject a)
        {
            var caller = McpCaller.Current;
            var d = InvoiceCreate.Take((string)a["draft_id"], InvoiceCreate.OwnerOf(caller), InvoiceCreate.KindBuySell);
            var b = all.FirstOrDefault(x => string.Equals(x.Config.Slug, d.Slug, StringComparison.OrdinalIgnoreCase))
                ?? throw new AgentException(Txt.F("NoSuchBase", d.Slug));
            if (!Enabled(b.Config)) throw new AgentException(Txt.F("BsWriteOff", b.Config.Slug));
            var od = b.OData;
            od.Check(ReceiptSet);
            var p = d.Body;
            string org = (string)p["org"], supplier = (string)p["supplier"], buyer = (string)p["buyer"];
            var slug = b.Config.Slug;
            var warnings = new JArray();
            var done = new List<JObject>();

            // Образцы (допущение 7): последнее поступление этой организации от этого поставщика, иначе — любое этой организации
            var rTpl = Last(od, ReceiptSet, $"Организация_Key eq {G(org)} and Контрагент_Key eq {G(supplier)} and ВидОперации eq '{OpPurchase}'")
                ?? Last(od, ReceiptSet, $"Организация_Key eq {G(org)} and ВидОперации eq '{OpPurchase}'");
            var rLine = ((JArray)rTpl?["Товары"])?.OfType<JObject>().FirstOrDefault();
            if (rTpl == null || rLine == null) throw new AgentException(Txt.S("BsNoReceiptTemplate"));
            var tplItem = One(od, ItemSet, (string)rLine["Номенклатура_Key"]);

            var rate = od.Rows("Catalog_СтавкиНДС", new Dictionary<string, string> { ["$select"] = "Ref_Key,Ставка,DeletionMark" })
                .OfType<JObject>().FirstOrDefault(r => (decimal?)r["Ставка"] == Z2File.VatRate && (bool?)r["DeletionMark"] != true);
            if (rate == null) throw new AgentException(Txt.F("BsNoVatRate", Z2File.VatRate));
            var rateKey = (string)rate["Ref_Key"];
            var comment = Txt.F("BsComment", d.Id);

            // 1. Новая номенклатура: вид, группа и папка — как у товара из образца; номер поставщика — в Артикул
            var lines = ((JArray)p["lines"]).OfType<JObject>().ToList();
            var created = new JArray();
            foreach (var l in lines.Where(l => Empty((string)l["item"])))
            {
                var name = ((string)l["name"]).Trim();
                var unit = (string)l["unit"];
                if (Empty(unit)) { unit = (string)tplItem?["БазоваяЕдиницаИзмерения_Key"]; warnings.Add(Txt.F("BsUnitFromTemplate", l["n"], name)); }
                var body = new JObject
                {
                    ["Description"] = name.Length > 100 ? name.Substring(0, 100) : name, ["НаименованиеПолное"] = name,
                    ["Артикул"] = ((string)l["code"] ?? "").Trim(), ["БазоваяЕдиницаИзмерения_Key"] = unit ?? InvoiceCreate.EmptyKey,
                    ["СтавкаНДС_Key"] = rateKey, ["Услуга"] = false, ["Комментарий"] = comment,
                };
                Copy(tplItem, body, "Parent_Key", "ВидНоменклатуры_Key", "НоменклатурнаяГруппа_Key");
                var title = Txt.F("BsItemTitle", name, slug);
                var item = Post(od, ItemSet, body, slug, "item", title, d.Id, done);
                l["item"] = item["Ref_Key"];
                if (Empty(l.Value<string>("unit"))) l["unit"] = unit;
                done.Add(new JObject { ["title"] = title });
                created.Add(new JObject { ["id"] = item["Ref_Key"], ["name"] = item["Description"], ["code"] = item["Code"], ["article"] = item["Артикул"] });
            }
            // Единица у найденного товара — из файла, иначе базовая единица карточки
            foreach (var l in lines.Where(l => Empty((string)l["unit"])))
                l["unit"] = (string)One(od, ItemSet, (string)l["item"])?["БазоваяЕдиницаИзмерения_Key"] ?? InvoiceCreate.EmptyKey;

            JObject Row(JObject l, int i, decimal sum) => new JObject
            {
                ["LineNumber"] = (i + 1).ToString(CultureInfo.InvariantCulture), ["Номенклатура_Key"] = l["item"], ["ЕдиницаИзмерения_Key"] = l["unit"],
                ["Коэффициент"] = 1, ["Количество"] = (decimal)l["qty"], ["Цена"] = Z2File.R2(sum / (decimal)l["qty"]), ["Сумма"] = sum,
                ["СтавкаНДС_Key"] = rateKey, ["СуммаНДС"] = Z2File.R2(sum * Z2File.VatRate / (100 + Z2File.VatRate)),
            };

            // 2. Поступление — записано, не проведено
            var rContract = Contract(od, supplier, org, "СПоставщиком", (string)rTpl["Контрагент_Key"] == supplier ? (string)rTpl["ДоговорКонтрагента_Key"] : null);
            if (rContract == null) warnings.Add(Txt.S("BsNoSupplierContract"));
            var receipt = new JObject
            {
                ["Date"] = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture),
                ["ВидОперации"] = OpPurchase, ["Организация_Key"] = org, ["Контрагент_Key"] = supplier, ["ДоговорКонтрагента_Key"] = rContract ?? InvoiceCreate.EmptyKey,
                ["НомерВходящегоДокумента"] = (string)p["number"] ?? "", ["КурсВзаиморасчетов"] = 1, ["КратностьВзаиморасчетов"] = "1",
                ["СуммаВключаетНДС"] = true, ["НДСВключенВСтоимость"] = false, ["Комментарий"] = comment,
            };
            if (p["date"] != null && p["date"].Type != JTokenType.Null) receipt["ДатаВходящегоДокумента"] = p["date"];
            Copy(rTpl, receipt, "ВалютаДокумента_Key", "ВидУчетаНУ_Key", "Склад_Key", "ТипЦен_Key", "СчетУчетаРасчетовПоАвансам_Key",
                "СчетУчетаРасчетовСКонтрагентом_Key", "УчитыватьНДС", "УчитыватьКПН", "СтруктурноеПодразделение_Key");
            var rRows = new JArray();
            for (var i = 0; i < lines.Count; i++)
            {
                var row = Row(lines[i], i, (decimal)lines[i]["sum"]);
                Copy(rLine, row, "СчетУчетаБУ_Key", "СчетУчетаНДС_Key", "НДСВидОборота", "НДСВидПоступления_Key", "СчетУчетаНУ_Key");
                rRows.Add(row);
            }
            receipt["Товары"] = rRows;
            receipt["СуммаДокумента"] = lines.Sum(l => (decimal)l["sum"]);
            var rTitle = Txt.F("BsReceiptTitle", (string)p["number"] ?? "—", (string)p["supplier_name"], slug);
            var rDoc = Post(od, ReceiptSet, receipt, slug, "receipt", rTitle, d.Id, done);
            done.Add(new JObject { ["title"] = rTitle });
            var warehouse = (string)rDoc["Склад_Key"];

            // 3. Реализация — отдельным документом с теми же строками (без «на основании»), записана, не проведена
            JObject sDoc = null;
            if (Empty(buyer)) warnings.Add(Txt.S("BsSaleSkippedBuyer"));
            else if (!SaleEnabled(b.Config)) warnings.Add(Txt.F("BsSaleSkippedWrite", slug));
            else
            {
                var sTpl = Last(od, SaleSet, $"Организация_Key eq {G(org)} and Контрагент_Key eq {G(buyer)} and ВидОперации eq '{OpSale}'")
                    ?? Last(od, SaleSet, $"Организация_Key eq {G(org)} and ВидОперации eq '{OpSale}'");
                var sLine = ((JArray)sTpl?["Товары"])?.OfType<JObject>().FirstOrDefault();
                if (sTpl == null || sLine == null) warnings.Add(Txt.S("BsNoSaleTemplate"));
                else
                {
                    var sContract = Contract(od, buyer, org, "СПокупателем", (string)sTpl["Контрагент_Key"] == buyer ? (string)sTpl["ДоговорКонтрагента_Key"] : null);
                    if (sContract == null) warnings.Add(Txt.S("BsNoBuyerContract"));
                    var sale = new JObject
                    {
                        ["Date"] = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture),
                        ["ВидОперации"] = OpSale, ["Организация_Key"] = org, ["Контрагент_Key"] = buyer, ["Грузополучатель_Key"] = buyer,
                        ["ДоговорКонтрагента_Key"] = sContract ?? InvoiceCreate.EmptyKey, ["Склад_Key"] = warehouse,
                        ["КурсВзаиморасчетов"] = 1, ["КратностьВзаиморасчетов"] = "1", ["СуммаВключаетНДС"] = true, ["УчитыватьАкциз"] = false, ["СуммаВключаетАкциз"] = false,
                        ["Комментарий"] = Txt.F("BsSaleComment", d.Id, (string)rDoc["Number"]),
                    };
                    Copy(sTpl, sale, "ВалютаДокумента_Key", "ВидУчетаНУ_Key", "БанковскийСчетОрганизации_Key", "ТипЦен_Key", "СчетУчетаРасчетовПоАвансам_Key",
                        "СчетУчетаРасчетовСКонтрагентом_Key", "УчитыватьНДС", "УчитыватьКПН", "СтруктурноеПодразделение_Key");
                    var sRows = new JArray();
                    for (var i = 0; i < lines.Count; i++)
                    {
                        var row = Row(lines[i], i, (decimal)lines[i]["sale_sum"]);
                        Copy(sLine, row, "НДСВидОперацииРеализации_Key", "СчетУчетаНДСПоРеализации_Key", "АкцизВидОперацииРеализации_Key", "СчетУчетаАкцизаПоРеализации_Key",
                            "СчетУчетаБУ_Key", "СчетУчетаНУ_Key", "СчетДоходовБУ_Key", "СчетДоходовНУ_Key", "СчетСписанияСебестоимостиБУ_Key", "СчетСписанияСебестоимостиНУ_Key");
                        CopySubconto(sLine, row, (string)lines[i]["item"]);
                        row["СуммаАкциза"] = 0;
                        row["КлючСвязи"] = i + 1;
                        sRows.Add(row);
                    }
                    sale["Товары"] = sRows;
                    sale["СуммаДокумента"] = lines.Sum(l => (decimal)l["sale_sum"]);
                    var sTitle = Txt.F("BsSaleTitle", (string)p["buyer_name"], slug);
                    sDoc = Post(od, SaleSet, sale, slug, "sale", sTitle, d.Id, done);
                }
            }

            JObject DocJson(JObject x) => new JObject
            {
                ["id"] = x["Ref_Key"], ["number"] = x["Number"], ["date"] = ((DateTime)x["Date"]).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["sum"] = x["СуммаДокумента"], ["posted"] = false,
            };
            return new JObject
            {
                ["base"] = slug,
                ["new_items"] = created,
                ["receipt"] = DocJson(rDoc).Also(o => { o["supplier"] = p["supplier_name"]; o["incoming_number"] = p["number"]; }),
                ["sale"] = sDoc == null ? (JToken)JValue.CreateNull() : DocJson(sDoc).Also(o => o["buyer"] = p["buyer_name"]),
                ["warnings"] = warnings,
                ["note"] = Txt.S("BsCreatedNote"),
            };
        }

        private static JObject Also(this JObject o, Action<JObject> a) { a(o); return o; }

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
