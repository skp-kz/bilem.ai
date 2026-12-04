using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using ExcelDataReader;

namespace Bilem.Agent.Core.Mcp
{
    /// <summary>
    /// Накладная поставщика в Excel (форма З-2, #109, specs/buy-sell.md) и дописанные клиентом справа цена продажи и БИН покупателя.
    /// Читаем по подписям полей, не по адресам ячеек: шапка бывает сдвинута, бывают .xls и .xlsx, бывают вторые листы.
    /// Только разбор и сверка — ничего не исправляем молча, расхождения уходят в предупреждения.
    /// </summary>
    public static class Z2File
    {
        public const decimal VatRate = 16m;

        public class Line
        {
            public int N;
            public int Row;
            public string Name, Code, Unit;
            public decimal? Qty, Price, Sum, Vat, SalePrice, SaleSum;
            /// <summary>Суммы продажи в файле нет (формула без сохранённого значения или пусто) — посчитана как количество × цена.</summary>
            public bool SaleSumComputed;
        }

        public class Doc
        {
            public string Sheet;
            public string SupplierName, SupplierBin, SupplierBinRaw, Recipient, Number, BuyerBin, BuyerHint;
            public DateTime? Date;
            public List<Line> Lines = new List<Line>();
            public decimal? TotalQty, TotalSum, TotalVat, TotalSale;
            public List<string> Warnings = new List<string>();
        }

        // ---------- чтение книги ----------

        /// <summary>Все листы книги: имя и ячейки [строка, колонка] с A1. .xls и .xlsx — ExcelDataReader определяет сам.</summary>
        public static List<(string Name, object[,] Cells)> ReadBook(byte[] data)
        {
            var res = new List<(string, object[,])>();
            try
            {
                using (var ms = new MemoryStream(data))
                using (var r = ExcelReaderFactory.CreateReader(ms))
                {
                    do
                    {
                        var rows = new List<object[]>();
                        var width = 0;
                        while (r.Read())
                        {
                            var row = new object[r.FieldCount];
                            for (var i = 0; i < r.FieldCount; i++) row[i] = r.GetValue(i);
                            rows.Add(row);
                            width = Math.Max(width, row.Length);
                        }
                        var g = new object[rows.Count, width];
                        for (var i = 0; i < rows.Count; i++)
                            for (var j = 0; j < rows[i].Length; j++) g[i, j] = rows[i][j];
                        res.Add((r.Name, g));
                    } while (r.NextResult());
                }
            }
            catch (Exception e) when (!(e is AgentException))
            {
                throw new AgentException(Txt.F("BsBadFile", e.Message.Trim().TrimEnd('.')));
            }
            return res;
        }

        /// <summary>Книга → накладная: первый лист, где нашлась таблица формы (лист со словами «накладная на отпуск» — раньше прочих).</summary>
        public static Doc Parse(byte[] data)
        {
            var sheets = ReadBook(data);
            var order = sheets.OrderBy(s => AllText(s.Cells).Any(t => t.Contains("накладная на отпуск")) ? 0 : 1).ToList();
            string firstWhy = null;
            foreach (var (name, cells) in order)
            {
                var d = ParseSheet(name, cells, out var why);
                if (d != null) return d;
                if (firstWhy == null) firstWhy = why;
            }
            throw new AgentException(Txt.F("BsNotZ2", firstWhy ?? Txt.S("BsNoTable")), Txt.S("BsHintNotZ2"));
        }

        // ---------- значения ячеек ----------

        internal static string Text(object v)
        {
            switch (v)
            {
                case null: return "";
                case string s: return s.Trim();
                case double d: return d.ToString("0.##########", CultureInfo.InvariantCulture);
                case DateTime dt: return dt.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);
                default: return Convert.ToString(v, CultureInfo.InvariantCulture)?.Trim() ?? "";
            }
        }

        /// <summary>Подпись для сравнения: без регистра, ё = е, перенос «Номенкла-\nтурный» склеен, пробелы схлопнуты.</summary>
        internal static string Norm(object v) =>
            Regex.Replace(Regex.Replace(Text(v), @"-\s*\n\s*", ""), @"\s+", " ").Trim().ToLowerInvariant().Replace('ё', 'е');

        internal static decimal? Num(object v)
        {
            switch (v)
            {
                case null: return null;
                case double d: return (decimal)d;
                case int i: return i;
                case long l: return l;
                case decimal m: return m;
            }
            var s = Regex.Replace(Text(v), @"[\s  ]", "").Replace(',', '.');
            return s.Length > 0 && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var x) ? x : (decimal?)null;
        }

        /// <summary>БИН/ИИН из ячейки: 12 цифр; 11 — потерян ведущий ноль (число в Excel), дополняем. Иначе null.</summary>
        internal static string Bin(object v)
        {
            var t = v is double d ? d.ToString("0", CultureInfo.InvariantCulture) : Text(v);
            var m = Regex.Match(Regex.Replace(t, @"[\s\-]", ""), @"(?<!\d)(\d{11,12})(?!\d)");
            if (!m.Success) return null;
            return m.Value.Length == 11 ? "0" + m.Value : m.Value;
        }

        internal static DateTime? Date(object v)
        {
            if (v is DateTime dt) return dt.Date;
            if (v is double d && d > 20000 && d < 80000) return DateTime.FromOADate(d).Date;
            var m = Regex.Match(Text(v), @"(\d{1,2})[./](\d{1,2})[./](\d{4})");
            if (m.Success && DateTime.TryParseExact($"{m.Groups[1].Value.PadLeft(2, '0')}.{m.Groups[2].Value.PadLeft(2, '0')}.{m.Groups[3].Value}",
                    "dd.MM.yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var p))
                return p;
            return null;
        }

        private static IEnumerable<string> AllText(object[,] g)
        {
            for (var r = 0; r < g.GetLength(0); r++)
                for (var c = 0; c < g.GetLength(1); c++)
                    if (g[r, c] != null) yield return Norm(g[r, c]);
        }

        private static (int R, int C)? Find(object[,] g, Func<string, bool> label, int fromRow = 0)
        {
            for (var r = fromRow; r < g.GetLength(0); r++)
                for (var c = 0; c < g.GetLength(1); c++)
                    if (g[r, c] != null && label(Norm(g[r, c]))) return (r, c);
            return null;
        }

        /// <summary>Первое непустое значение правее подписи в той же строке (до следующей подписи stop).</summary>
        private static object RightOf(object[,] g, int r, int c, Func<string, bool> stop = null)
        {
            for (var j = c + 1; j < g.GetLength(1); j++)
            {
                if (g[r, j] == null || Text(g[r, j]).Length == 0) continue;
                if (stop != null && stop(Norm(g[r, j]))) return null;
                return g[r, j];
            }
            return null;
        }

        /// <summary>Значение под подписью: следующие две строки, та же колонка и до трёх правее (объединённые ячейки).</summary>
        private static object Below(object[,] g, int r, int c)
        {
            for (var i = r + 1; i <= Math.Min(r + 2, g.GetLength(0) - 1); i++)
                for (var j = c; j <= Math.Min(c + 3, g.GetLength(1) - 1); j++)
                    if (g[i, j] != null && Text(g[i, j]).Length > 0) return g[i, j];
            return null;
        }

        private static bool IsBinLabel(string s) => s == "иин/бин" || s == "бин/иин" || s == "бин" || s == "иин" || s == "иин (бин)" || s == "бин (иин)";

        // ---------- разбор листа ----------

        internal static Doc ParseSheet(string sheet, object[,] g, out string why)
        {
            why = null;
            // Таблица: строка, где есть «Наименование…» и «Количество»
            int hr = -1;
            for (var r = 0; r < g.GetLength(0) && hr < 0; r++)
            {
                var row = Enumerable.Range(0, g.GetLength(1)).Select(c => Norm(g[r, c])).ToList();
                if (row.Any(s => s.StartsWith("наименование")) && row.Any(s => s.Contains("количество"))) hr = r;
            }
            if (hr < 0) { why = Txt.S("BsNoTable"); return null; }

            int Col(Func<string, bool> p, int from = 0)
            {
                for (var c = from; c < g.GetLength(1); c++) if (p(Norm(g[hr, c]))) return c;
                return -1;
            }
            var nameCol = Col(s => s.StartsWith("наименование"));
            var codeCol = Col(s => s.StartsWith("номенклатурн") || s.StartsWith("код"));
            var unitCol = Col(s => s.StartsWith("единица") || s.StartsWith("ед."));
            var qtyCol = Col(s => s.Contains("количество"));
            var priceCol = Col(s => s.StartsWith("цена"));
            var sumCol = Col(s => s.StartsWith("сумма с ндс"));
            var vatCol = Col(s => s.StartsWith("сумма ндс"));
            // «Количество» делится на «подлежит отпуску» / «отпущено» строкой ниже — берём «отпущено»
            if (hr + 1 < g.GetLength(0))
                for (var c = 0; c < g.GetLength(1); c++)
                    if (Norm(g[hr + 1, c]) == "отпущено") qtyCol = c;
            var missing = new List<string>();
            if (codeCol < 0) missing.Add("«Номенклатурный номер»");
            if (unitCol < 0) missing.Add("«Единица измерения»");
            if (priceCol < 0) missing.Add("«Цена за единицу»");
            if (sumCol < 0) missing.Add("«Сумма с НДС»");
            if (vatCol < 0) missing.Add("«Сумма НДС»");
            if (missing.Count > 0) { why = Txt.F("BsMissingColumns", string.Join(", ", missing)); return null; }
            var formEnd = Math.Max(vatCol, Math.Max(sumCol, priceCol));

            var d = new Doc { Sheet = sheet };

            // Шапка: поставщик и его БИН, номер и дата, получатель
            var org = Find(g, s => s == "организация (индивидуальный предприниматель)");
            if (org != null) d.SupplierName = Text(RightOf(g, org.Value.R, org.Value.C, IsBinLabel));
            var sender = Find(g, s => s.StartsWith("организация (индивидуальный предприниматель)") && s.EndsWith("отправитель"));
            if (string.IsNullOrEmpty(d.SupplierName) && sender != null) d.SupplierName = Text(Below(g, sender.Value.R, sender.Value.C));
            var recipient = Find(g, s => s.StartsWith("организация (индивидуальный предприниматель)") && s.EndsWith("получатель"));
            if (recipient != null) d.Recipient = Text(Below(g, recipient.Value.R, recipient.Value.C));
            var binAt = Find(g, IsBinLabel);
            if (binAt != null && binAt.Value.R < hr)
            {
                var raw = RightOf(g, binAt.Value.R, binAt.Value.C);
                d.SupplierBin = Bin(raw);
                if (d.SupplierBin == null && raw != null) d.SupplierBinRaw = Text(raw);
            }
            var num = Find(g, s => s == "номер документа");
            if (num != null) d.Number = Text(Below(g, num.Value.R, num.Value.C));
            var date = Find(g, s => s == "дата составления");
            if (date != null) d.Date = Date(Below(g, date.Value.R, date.Value.C));

            // Строки товаров — до строки «Итого»
            var totalRow = -1;
            for (var r = hr + 1; r < g.GetLength(0); r++)
            {
                if (Enumerable.Range(0, formEnd + 1).Any(c => Norm(g[r, c]).StartsWith("итого"))) { totalRow = r; break; }
                var name = Regex.Replace(Text(g[r, nameCol]), @"\s+", " ");
                if (name.Length == 0 || Regex.IsMatch(name, @"^\d+$")) continue; // пусто или строка нумерации граф «1 2 3 …»
                var qty = Num(g[r, qtyCol]);
                if (qty == null) continue;
                var l = new Line
                {
                    N = d.Lines.Count + 1, Row = r + 1, Name = name, Code = Text(g[r, codeCol]), Unit = Text(g[r, unitCol]),
                    Qty = qty, Price = Num(g[r, priceCol]), Sum = Num(g[r, sumCol]), Vat = Num(g[r, vatCol]),
                };
                // Правее формы: первое число — цена продажи за единицу, второе — сумма продажи
                var right = Enumerable.Range(formEnd + 1, Math.Max(0, g.GetLength(1) - formEnd - 1)).Select(c => Num(g[r, c])).Where(x => x != null).ToList();
                if (right.Count > 0) l.SalePrice = right[0];
                if (right.Count > 1) l.SaleSum = right[1];
                if (l.SalePrice != null && l.SaleSum == null) { l.SaleSum = R2(l.SalePrice.Value * qty.Value); l.SaleSumComputed = true; }
                d.Lines.Add(l);
            }
            if (d.Lines.Count == 0) { why = Txt.S("BsNoLines"); return null; }
            if (totalRow >= 0)
            {
                d.TotalQty = Num(g[totalRow, qtyCol]);
                d.TotalSum = Num(g[totalRow, sumCol]);
                d.TotalVat = Num(g[totalRow, vatCol]);
                d.TotalSale = Enumerable.Range(formEnd + 1, Math.Max(0, g.GetLength(1) - formEnd - 1)).Select(c => Num(g[totalRow, c])).LastOrDefault(x => x != null);
            }

            // Покупатель — БИН строкой выше над ценой продажи (договорённость 4.12): правее формы, выше первой строки товаров
            var firstRow = d.Lines[0].Row - 1;
            for (var r = Math.Max(0, hr - 3); r < firstRow && d.BuyerBin == null; r++)
                for (var c = formEnd + 1; c < g.GetLength(1) && d.BuyerBin == null; c++)
                    d.BuyerBin = Bin(g[r, c]);
            if (d.BuyerBin == null)
            {
                // Слово вместо БИН («ПАТП») — покажем как подсказку, искать по нему не будем
                for (var r = Math.Max(0, hr - 3); r < hr && d.BuyerHint == null; r++)
                    for (var c = formEnd + 1; c < g.GetLength(1) && d.BuyerHint == null; c++)
                    {
                        var t = Text(g[r, c]);
                        if (t.Length > 1 && Regex.IsMatch(t, @"\p{L}")) d.BuyerHint = t;
                    }
            }
            Check(d);
            return d;
        }

        internal static decimal R2(decimal v) => Math.Round(v, 2, MidpointRounding.AwayFromZero);

        private static string M(decimal? v) => v == null ? "—" : v.Value.ToString("#,0.00", CultureInfo.GetCultureInfo("ru-RU"));

        /// <summary>Сверка до показа плана: строка, «Итого», НДС, продажа. Расхождение — предупреждение, не правка.</summary>
        internal static void Check(Doc d)
        {
            var w = d.Warnings;
            if (string.IsNullOrEmpty(d.SupplierName)) w.Add(Txt.S("BsNoSupplier"));
            if (d.SupplierBin == null) w.Add(d.SupplierBinRaw != null ? Txt.F("BsBadSupplierBin", d.SupplierBinRaw) : Txt.S("BsNoSupplierBin"));
            if (string.IsNullOrEmpty(d.Number)) w.Add(Txt.S("BsNoNumber"));
            if (d.Date == null) w.Add(Txt.S("BsNoDate"));
            if (d.BuyerBin == null) w.Add(d.BuyerHint != null ? Txt.F("BsBuyerWord", d.BuyerHint) : Txt.S("BsNoBuyerBin"));

            foreach (var l in d.Lines)
            {
                if (l.Name.Length < 3 || !Regex.IsMatch(l.Name, @"\p{L}{2}")) w.Add(Txt.F("BsJunkName", l.N, l.Name));
                if (l.Price == null || l.Sum == null) { w.Add(Txt.F("BsNoPurchase", l.N)); continue; }
                var q = l.Qty.Value;
                if (q <= 0) w.Add(Txt.F("BsBadQty", l.N, q));
                if (Math.Abs(q * l.Price.Value - l.Sum.Value) > 0.01m + Math.Abs(q) * 0.005m)
                    w.Add(Txt.F("BsLineMismatch", l.N, q, M(l.Price), M(R2(q * l.Price.Value)), M(l.Sum)));
                if (l.Vat != null && Math.Abs(R2(l.Sum.Value * VatRate / (100 + VatRate)) - l.Vat.Value) > 0.01m)
                    w.Add(Txt.F("BsVatMismatch", l.N, M(l.Vat), M(R2(l.Sum.Value * VatRate / (100 + VatRate)))));
                if (l.SalePrice == null) { w.Add(Txt.F("BsNoSalePrice", l.N)); continue; }
                if (!l.SaleSumComputed && Math.Abs(q * l.SalePrice.Value - l.SaleSum.Value) > 0.01m + Math.Abs(q) * 0.005m)
                    w.Add(Txt.F("BsSaleMismatch", l.N, q, M(l.SalePrice), M(R2(q * l.SalePrice.Value)), M(l.SaleSum)));
                if (l.SalePrice.Value < l.Price.Value) w.Add(Txt.F("BsSaleBelow", l.N, M(l.SalePrice), M(l.Price)));
            }

            var sum = d.Lines.Sum(l => l.Sum ?? 0m);
            if (d.TotalSum == null) w.Add(Txt.S("BsNoTotal"));
            else if (Math.Abs(sum - d.TotalSum.Value) > 0.01m) w.Add(Txt.F("BsTotalMismatch", M(sum), M(d.TotalSum)));
            var vat = d.Lines.Sum(l => l.Vat ?? 0m);
            if (d.TotalVat != null && Math.Abs(vat - d.TotalVat.Value) > 0.01m) w.Add(Txt.F("BsTotalVatMismatch", M(vat), M(d.TotalVat)));
            var qty = d.Lines.Sum(l => l.Qty ?? 0m);
            if (d.TotalQty != null && Math.Abs(qty - d.TotalQty.Value) > 0.0005m) w.Add(Txt.F("BsTotalQtyMismatch", qty, d.TotalQty));
            var sale = d.Lines.Sum(l => l.SaleSum ?? 0m);
            if (d.TotalSale != null && d.Lines.All(l => l.SaleSum != null) && Math.Abs(sale - d.TotalSale.Value) > 0.01m)
                w.Add(Txt.F("BsSaleTotalMismatch", M(sale), M(d.TotalSale)));
        }
    }
}
