using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security;
using System.Text;
using Bilem.Agent.Core;
using Bilem.Agent.Core.Mcp;
using Xunit;

namespace Bilem.Agent.Core.Tests
{
    /// <summary>#109 «Купил-продал», шаг 1: разбор накладной З-2 из Excel по подписям полей и сверка — без базы.</summary>
    // Общее хранилище черновиков (InvoiceCreate.ClearDrafts): классы с черновиками — последовательно
    [Collection("drafts")]
    public class BuySellTests
    {
        // ---------- маленький .xlsx в памяти: ячейки по адресам, строки — inlineStr, числа — n, формула без значения ----------

        private static byte[] Xlsx(IDictionary<string, object> cells, string sheet = "Лист_1")
        {
            string Cell(string a, object v)
            {
                if (v is string f && f.StartsWith("=")) return $"<c r=\"{a}\"><f>{SecurityElement.Escape(f.Substring(1))}</f></c>";
                if (v is string s) return $"<c r=\"{a}\" t=\"inlineStr\"><is><t xml:space=\"preserve\">{SecurityElement.Escape(s)}</t></is></c>";
                return $"<c r=\"{a}\"><v>{Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture)}</v></c>";
            }
            int RowOf(string a) => int.Parse(new string(a.SkipWhile(char.IsLetter).ToArray()));
            int ColOf(string a) => a.TakeWhile(char.IsLetter).Aggregate(0, (n, ch) => n * 26 + ch - 'A' + 1);
            var rows = cells.GroupBy(kv => RowOf(kv.Key)).OrderBy(g => g.Key)
                .Select(g => $"<row r=\"{g.Key}\">" + string.Concat(g.OrderBy(kv => ColOf(kv.Key)).Select(kv => Cell(kv.Key, kv.Value))) + "</row>");
            var ws = "<?xml version=\"1.0\" encoding=\"UTF-8\"?><worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData>"
                + string.Concat(rows) + "</sheetData></worksheet>";
            var parts = new Dictionary<string, string>
            {
                ["[Content_Types].xml"] = "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/><Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/><Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/></Types>",
                ["_rels/.rels"] = "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>",
                ["xl/workbook.xml"] = $"<?xml version=\"1.0\" encoding=\"UTF-8\"?><workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets><sheet name=\"{sheet}\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>",
                ["xl/_rels/workbook.xml.rels"] = "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet1.xml\"/></Relationships>",
                ["xl/worksheets/sheet1.xml"] = ws,
            };
            using (var ms = new MemoryStream())
            {
                using (var z = new ZipArchive(ms, ZipArchiveMode.Create, true))
                    foreach (var p in parts)
                        using (var w = new StreamWriter(z.CreateEntry(p.Key).Open(), new UTF8Encoding(false))) w.Write(p.Value);
                return ms.ToArray();
            }
        }

        /// <summary>Как образец z2-sample-buy-sell.xlsx (4.12): шапка, одна строка, БИН покупателя в AX20, сумма продажи — формула.</summary>
        private static Dictionary<string, object> Sample(int shift = 0, object supplierBin = null, object buyerBin = null)
        {
            string A(string col, int row) => col + (row + shift);
            var c = new Dictionary<string, object>
            {
                ["AW6"] = "Форма З-2",
                ["A9"] = "Организация (индивидуальный предприниматель)", ["N9"] = "Товарищество с ограниченной ответственностью \"Тест Поставщик\"",
                ["AN9"] = "ИИН/БИН", ["AQ9"] = supplierBin ?? "010640000017",
                ["AP12"] = "Номер документа", ["AT12"] = "Дата составления", ["AP13"] = "00000000157", ["AT13"] = "30.11.2026",
                ["A15"] = "НАКЛАДНАЯ НА ОТПУСК ЗАПАСОВ НА СТОРОНУ",
                ["A18"] = "Организация (индивидуальный предприниматель) - отправитель", ["L18"] = "Организация (индивидуальный предприниматель) - получатель",
                ["A19"] = "Товарищество с ограниченной ответственностью \"Тест Поставщик\"", ["L19"] = "ТОО \"Тест Ромашка\"",
                ["AX20"] = buyerBin ?? "201140000025",
                ["A21"] = "Номер по порядку", ["C21"] = "Наименование, характеристика", ["O21"] = "Номенкла-\nтурный номер", ["T21"] = "Единица измерения",
                ["W21"] = "Количество", ["AF21"] = "Цена за единицу, в теңге", ["AL21"] = "Сумма с НДС, в теңге", ["AR21"] = "Сумма НДС, в теңге",
                ["AX21"] = "Цена продажи за ед.", ["AY21"] = "Сумма",
                ["W22"] = "подлежит отпуску", ["AB22"] = "отпущено",
                ["A23"] = "1", ["C23"] = "2", ["O23"] = "3", ["T23"] = "4", ["W23"] = "5", ["AB23"] = "6", ["AF23"] = "7", ["AL23"] = "8", ["AR23"] = "9",
                ["A24"] = "1", ["C24"] = "Стропа динамическая 9м (тест)", ["O24"] = "00000001296", ["T24"] = "шт",
                ["W24"] = 2, ["AB24"] = 2, ["AF24"] = 28800, ["AL24"] = 57600, ["AR24"] = 7944.83, ["AX24"] = 32000, ["AY24"] = "=AX24*W24",
                ["V25"] = "Итого", ["W25"] = 2, ["AB25"] = 2, ["AF25"] = "х", ["AL25"] = 57600, ["AR25"] = 7944.83, ["AX25"] = "ИТОГО", ["AY25"] = 64000,
                ["A27"] = "Всего отпущено количество запасов (прописью)",
            };
            if (shift == 0) return c;
            return c.ToDictionary(kv => new string(kv.Key.TakeWhile(char.IsLetter).ToArray()) + (int.Parse(new string(kv.Key.SkipWhile(char.IsLetter).ToArray())) + shift), kv => kv.Value);
        }

        [Fact]
        public void SampleParsedByLabels()
        {
            var d = Z2File.Parse(Xlsx(Sample()));
            Assert.Equal("Лист_1", d.Sheet);
            Assert.Equal("Товарищество с ограниченной ответственностью \"Тест Поставщик\"", d.SupplierName);
            Assert.Equal("010640000017", d.SupplierBin);
            Assert.Equal("ТОО \"Тест Ромашка\"", d.Recipient);
            Assert.Equal("00000000157", d.Number);
            Assert.Equal(new DateTime(2026, 11, 30), d.Date);
            Assert.Equal("201140000025", d.BuyerBin);
            var l = Assert.Single(d.Lines);
            Assert.Equal("Стропа динамическая 9м (тест)", l.Name);
            Assert.Equal("00000001296", l.Code);
            Assert.Equal("шт", l.Unit);
            Assert.Equal(2m, l.Qty);
            Assert.Equal(28800m, l.Price);
            Assert.Equal(57600m, l.Sum);
            Assert.Equal(7944.83m, l.Vat);
            Assert.Equal(32000m, l.SalePrice);
            Assert.Equal(64000m, l.SaleSum);
            Assert.True(l.SaleSumComputed); // AY24 — формула без сохранённого значения
            Assert.Equal(57600m, d.TotalSum);
            Assert.Equal(64000m, d.TotalSale);
            Assert.Empty(d.Warnings);
        }

        [Fact]
        public void HeaderShiftedByThreeRows()
        {
            var d = Z2File.Parse(Xlsx(Sample(shift: 3)));
            Assert.Equal("00000000157", d.Number);
            Assert.Equal("201140000025", d.BuyerBin);
            Assert.Equal(27, Assert.Single(d.Lines).Row);
            Assert.Empty(d.Warnings);
        }

        [Fact]
        public void BinsWrittenAsNumbersGetLeadingZero()
        {
            var d = Z2File.Parse(Xlsx(Sample(supplierBin: 10640000017d, buyerBin: 201140000025d)));
            Assert.Equal("010640000017", d.SupplierBin);
            Assert.Equal("201140000025", d.BuyerBin);
        }

        [Fact]
        public void WordInsteadOfBuyerBinIsWarned()
        {
            var d = Z2File.Parse(Xlsx(Sample(buyerBin: "ПАТП")));
            Assert.Null(d.BuyerBin);
            Assert.Equal("ПАТП", d.BuyerHint);
            Assert.Contains(d.Warnings, w => w.Contains("«ПАТП»"));
        }

        [Fact]
        public void MismatchesAreWarnedNotFixed()
        {
            var c = Sample();
            c["AL24"] = 57000;          // кол × цена ≠ сумма, и строки ≠ «Итого»
            c["AX24"] = 20000;          // продажа ниже закупки
            c["AY24"] = 45000;          // кол × цена продажи ≠ сумма продажи
            var d = Z2File.Parse(Xlsx(c));
            d.Warnings = d.Warnings.Select(w => w.Replace(' ', ' ').Replace(' ', ' ')).ToList(); // разряды ru-RU — неразрывный пробел
            var l = Assert.Single(d.Lines);
            Assert.Equal(57000m, l.Sum);
            Assert.False(l.SaleSumComputed);
            Assert.Contains(d.Warnings, w => w.StartsWith("Строка 1: 2 × 28 800,00 = 57 600,00"));
            Assert.Contains(d.Warnings, w => w.StartsWith("Сумма строк 57 000,00"));
            Assert.Contains(d.Warnings, w => w.Contains("ниже цены закупки"));
            Assert.Contains(d.Warnings, w => w.StartsWith("Строка 1, продажа"));
            Assert.Contains(d.Warnings, w => w.StartsWith("НДС в накладной") || w.Contains("по ставке 16%"));
        }

        [Fact]
        public void MissingSalePriceAndJunkName()
        {
            var c = Sample();
            c["C24"] = "ёё";
            c.Remove("AX24"); c.Remove("AY24");
            var d = Z2File.Parse(Xlsx(c));
            Assert.Contains(d.Warnings, w => w.Contains("«ёё» похоже на ошибку"));
            Assert.Contains(d.Warnings, w => w.Contains("нет цены продажи"));
        }

        [Fact]
        public void FreeTableIsNotZ2()
        {
            var c = new Dictionary<string, object>
            {
                ["A1"] = "№", ["B1"] = "Наименование", ["C1"] = "Ед.", ["D1"] = "Шт", ["E1"] = "Цена", ["F1"] = "сумма",
                ["A2"] = 1, ["B2"] = "Стропа", ["C2"] = "шт", ["D2"] = 2, ["E2"] = 100, ["F2"] = 200,
            };
            var e = Assert.Throws<AgentException>(() => Z2File.Parse(Xlsx(c)));
            Assert.StartsWith("Файл не похож на накладную", e.Message);
        }

        [Fact]
        public void NotExcelRejected()
        {
            Assert.Throws<AgentException>(() => Z2File.Parse(Encoding.UTF8.GetBytes("просто текст")));
            Assert.Throws<AgentException>(() => BuySell.Decode("", "a.xlsx"));
            Assert.Throws<AgentException>(() => BuySell.Decode("AAAA", "накладная.pdf"));
            Assert.Throws<AgentException>(() => BuySell.Decode("не base64!", "a.xlsx"));
            Assert.Equal(new byte[] { 1, 2, 3 }, BuySell.Decode("data:application/octet-stream;base64,AQID", "a.xls"));
        }

        [Theory]
        [InlineData("10640000017", "010640000017")]
        [InlineData("010640000017", "010640000017")]
        [InlineData("БИН 201140000025", "201140000025")]
        [InlineData("1234567890", null)]
        [InlineData("ПАТП", null)]
        public void BinFromCell(string cell, string want) => Assert.Equal(want, Z2File.Bin(cell));

        [Theory]
        [InlineData("компл", "комплект")]
        [InlineData("комплект", "комплект")]
        [InlineData("шт.", "шт")]
        [InlineData("кг", "кг")]
        [InlineData("бухта", null)]
        public void UnitsMatchByPrefix(string raw, string want)
        {
            var units = new List<BuySell.Unit> { new BuySell.Unit { Key = "1", Name = "шт" }, new BuySell.Unit { Key = "2", Name = "комплект" }, new BuySell.Unit { Key = "3", Name = "кг" } };
            Assert.Equal(want, BuySell.MatchUnit(units, raw)?.Name);
        }
    }
}
