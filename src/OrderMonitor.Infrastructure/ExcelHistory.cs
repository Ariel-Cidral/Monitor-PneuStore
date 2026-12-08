using System.Globalization;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using OrderMonitor.Core;

namespace OrderMonitor.Infrastructure;

public static class ExcelHistory
{
    private static readonly string[] Headers = ["Pedido", "Confirmado em", "Início", "Loja", "Forma de pagamento", "Total (R$)"];
    private const uint TitleStyle = 1;
    private const uint DateStyle = 2;
    private const uint CurrencyStyle = 3;

    public static void Save(string path, IReadOnlyList<ExecutionRecord> records)
    {
        var confirmed = records
            .Where(record => record.Status == ExecutionStatus.Success && !string.IsNullOrWhiteSpace(record.Identifier))
            .OrderByDescending(record => record.FinishedAt)
            .ThenByDescending(record => record.Id)
            .ToArray();
        var temporary = Path.Combine(Path.GetDirectoryName(path)!, $"{Guid.NewGuid():N}.tmp");
        try
        {
            using (var document = SpreadsheetDocument.Create(temporary, SpreadsheetDocumentType.Workbook))
            {
                var workbook = document.AddWorkbookPart();
                workbook.Workbook = new Workbook(new BookViews(new WorkbookView()));
                workbook.AddNewPart<WorkbookStylesPart>().Stylesheet = CreateStyles();

                var sheet = workbook.AddNewPart<WorksheetPart>();
                var rows = new SheetData(
                    new Row(TextCell("Pedidos confirmados", TitleStyle)) { Height = 32, CustomHeight = true },
                    new Row(TextCell($"{confirmed.Length} pedido(s) com número registrado pela loja")),
                    new Row(),
                    new Row(Headers.Select(header => TextCell(header))));
                foreach (var record in confirmed)
                {
                    rows.Append(new Row(
                        TextCell(record.Identifier),
                        DateCell(record.FinishedAt),
                        DateCell(record.StartedAt),
                        TextCell(record.StoreHost),
                        TextCell(record.PaymentMethod.ToString()),
                        NumberCell(record.OrderTotal, CurrencyStyle)));
                }

                // O Excel espera uma linha de dados mesmo quando a tabela está vazia.
                if (confirmed.Length == 0) rows.Append(new Row(new Cell()));

                var table = sheet.AddNewPart<TableDefinitionPart>();
                var range = $"A4:F{4 + Math.Max(1, confirmed.Length)}";
                table.Table = new Table(
                    new AutoFilter { Reference = range },
                    new TableColumns(Headers.Select((header, i) => new TableColumn { Id = (uint)i + 1, Name = header }))
                        { Count = (uint)Headers.Length },
                    new TableStyleInfo { Name = "TableStyleMedium9", ShowRowStripes = true })
                {
                    Id = 1,
                    Name = "PedidosConfirmados",
                    DisplayName = "PedidosConfirmados",
                    Reference = range,
                    TotalsRowShown = false
                };

                sheet.Worksheet = new Worksheet(
                    new SheetViews(new SheetView(new Pane
                    {
                        HorizontalSplit = 1, VerticalSplit = 4, TopLeftCell = "B5",
                        ActivePane = PaneValues.BottomRight, State = PaneStateValues.Frozen
                    }) { WorkbookViewId = 0, ShowGridLines = false }),
                    new Columns(
                        Width(1, 1, 22), Width(2, 3, 23), Width(4, 4, 29), Width(5, 5, 23), Width(6, 6, 18)),
                    rows,
                    new MergeCells(new MergeCell { Reference = "A1:F1" }, new MergeCell { Reference = "A2:F2" }),
                    new TableParts(new TablePart { Id = sheet.GetIdOfPart(table) }) { Count = 1 });
                workbook.Workbook.AppendChild(new Sheets()).Append(new Sheet
                {
                    Id = workbook.GetIdOfPart(sheet), SheetId = 1, Name = "Pedidos"
                });
            }

            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static Stylesheet CreateStyles() => new(
        new NumberingFormats(
            new NumberingFormat { NumberFormatId = 164, FormatCode = "dd/mm/yyyy hh:mm" },
            new NumberingFormat { NumberFormatId = 165, FormatCode = "\"R$\" #,##0.00" }) { Count = 2 },
        new Fonts(
            new Font(new FontSize { Val = 11 }, new FontName { Val = "Calibri" }),
            new Font(new Bold(), new FontSize { Val = 18 }, new Color { Rgb = "FFFFFFFF" }, new FontName { Val = "Calibri" })) { Count = 2 },
        new Fills(
            new Fill(new PatternFill { PatternType = PatternValues.None }),
            new Fill(new PatternFill { PatternType = PatternValues.Gray125 }),
            new Fill(new PatternFill(new ForegroundColor { Rgb = "FF183747" }, new BackgroundColor { Indexed = 64 })
                { PatternType = PatternValues.Solid })) { Count = 3 },
        new Borders(new Border()) { Count = 1 },
        new CellStyleFormats(new CellFormat()) { Count = 1 },
        new CellFormats(
            new CellFormat { FormatId = 0 },
            new CellFormat(new Alignment { Vertical = VerticalAlignmentValues.Center })
                { FormatId = 0, FontId = 1, FillId = 2, ApplyFont = true, ApplyFill = true, ApplyAlignment = true },
            new CellFormat { FormatId = 0, NumberFormatId = 164, ApplyNumberFormat = true },
            new CellFormat { FormatId = 0, NumberFormatId = 165, ApplyNumberFormat = true }) { Count = 4 },
        new CellStyles(new CellStyle { Name = "Normal", FormatId = 0, BuiltinId = 0 }) { Count = 1 });

    private static Column Width(uint from, uint to, double width) =>
        new() { Min = from, Max = to, Width = width, CustomWidth = true };

    private static Cell TextCell(string? value, uint style = 0) => value is null ? new Cell() : new Cell
    {
        DataType = CellValues.InlineString,
        StyleIndex = style,
        InlineString = new InlineString(new Text(value.Length > 32_767 ? value[..32_767] : value))
    };

    private static Cell DateCell(DateTime value) => value == default
        ? new Cell()
        : NumberCell((decimal)value.ToOADate(), DateStyle);

    private static Cell NumberCell(decimal? value, uint style) => value is null ? new Cell() : new Cell
    {
        DataType = CellValues.Number,
        StyleIndex = style,
        CellValue = new CellValue(value.Value.ToString(CultureInfo.InvariantCulture))
    };
}
