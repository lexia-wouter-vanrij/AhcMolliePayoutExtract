using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using CsvHelper;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using QuestPDF.Previewer;

// QuestPDF setup
QuestPDF.Settings.License = LicenseType.Community;

var apiKey = Environment.GetEnvironmentVariable("MOLLIE_API_KEY")
             ?? throw new Exception("Set MOLLIE_API_KEY environment variable.");

var outDir = args.Length > 0 ? args[0] : "settlements";
Directory.CreateDirectory(outDir);

using var http = new HttpClient();
http.BaseAddress = new Uri("https://api.mollie.com/v2/");
http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

var settlementListJson = await http.GetStringAsync("settlements?limit=50");
using var settlementList = JsonDocument.Parse(settlementListJson);

var settlements = settlementList
    .RootElement
    .GetProperty("_embedded")
    .GetProperty("settlements")
    .EnumerateArray();

foreach (var settlement in settlements)
{
    var id = settlement.GetProperty("id").GetString()!;
    var reference = settlement.GetProperty("reference").GetString() ?? id;
    var createdAt = settlement.GetProperty("createdAt").GetString() ?? "Unknown Date";

    Console.WriteLine($"Settlement: {reference} (Date: {createdAt})");

    var detailJson = await http.GetStringAsync($"settlements/{id}");
    using var detail = JsonDocument.Parse(detailJson);

    if (!detail.RootElement.TryGetProperty("_links", out var links) ||
        !links.TryGetProperty("report", out var reportLink) ||
        !reportLink.TryGetProperty("href", out var hrefElement))
    {
        Console.WriteLine("  No report link found.");
        continue;
    }

    var reportUrl = hrefElement.GetString()!;

    // Vaak kun je format=csv toevoegen als de link dat ondersteunt.
    var csvUrl = reportUrl.Contains('?')
        ? $"{reportUrl}&format=csv"
        : $"{reportUrl}?format=csv";

    using var csvRequest = new HttpRequestMessage(HttpMethod.Get, csvUrl);
    csvRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
    csvRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/csv"));

    var csvResponse = await http.SendAsync(csvRequest);
    csvResponse.EnsureSuccessStatusCode();

    var csvText = await csvResponse.Content.ReadAsStringAsync();

    var safeRef = SafeFileName(reference);
    var csvFile = Path.Combine(outDir, $"{safeRef}.csv");
    await File.WriteAllTextAsync(csvFile, csvText);

    Console.WriteLine($"  Saved: {csvFile}");

    // CSV inlezen voor verdere verwerking
    using var reader = new StringReader(csvText);
    using var csv = new CsvReader(reader, CultureInfo.InvariantCulture);

    var records = csv.GetRecords<dynamic>().ToList();

    decimal incassoOnderweg = 0;
    decimal transactionFees = 0;
    decimal other = 0;

    foreach (var record in records)
    {
        var dict = (IDictionary<string, object>)record;
        
        string omschrijving = dict.TryGetValue("Omschrijving", out var o) ? o?.ToString() ?? "" : "";
        string bedragStr = dict.TryGetValue("Bedrag", out var b) ? b?.ToString() ?? "0" : "0";
        
        // Mollie CSV bedrag is usually like "12.34" or "12,34" depending on culture, 
        // but often standard decimal format. CsvHelper with InvariantCulture should handle it if it's dot.
        if (!decimal.TryParse(bedragStr, NumberStyles.Any, CultureInfo.InvariantCulture, out decimal bedrag))
        {
            // Try with comma just in case
            decimal.TryParse(bedragStr, NumberStyles.Any, new CultureInfo("nl-NL"), out bedrag);
        }

        if (omschrijving.Contains("F: "))
        {
            incassoOnderweg += bedrag;
        }
        else if (omschrijving.Contains("LISA B.V. Application fees") || omschrijving.Contains("Withheld fees"))
        {
            transactionFees += bedrag;
        }
        else
        {
            other += bedrag;
        }
    }

    decimal total = incassoOnderweg + transactionFees + other;

    // Generate PDF
    var pdfFile = Path.Combine(outDir, $"{safeRef}.pdf");
    Document.Create(container =>
    {
        container.Page(page =>
        {
            page.Size(PageSizes.A4);
            page.Margin(2, Unit.Centimetre);
            page.PageColor(Colors.White);
            page.DefaultTextStyle(x => x.FontSize(12));

            page.Header().Text("Mollie payout report").FontSize(20).SemiBold().FontColor(Colors.Blue.Medium);

            page.Content().PaddingVertical(10).Column(column =>
            {
                column.Spacing(5);
                column.Item().Text($"Payout reference: {reference}");
                column.Item().Text($"Payout date: {createdAt}");
                
                column.Item().PaddingTop(10).Text("Payout Table").FontSize(14).SemiBold();
                
                column.Item().Table(table =>
                {
                    table.ColumnsDefinition(columns =>
                    {
                        columns.RelativeColumn();
                        columns.RelativeColumn();
                    });

                    table.Header(header =>
                    {
                        header.Cell().Element(CellStyle).Text("Category");
                        header.Cell().Element(CellStyle).Text("Amount");

                        static IContainer CellStyle(IContainer container)
                        {
                            return container.DefaultTextStyle(x => x.SemiBold()).PaddingVertical(5).BorderBottom(1).BorderColor(Colors.Black);
                        }
                    });

                    table.Cell().Element(ValueStyle).Text("Incasso onderweg");
                    table.Cell().Element(ValueStyle).Text($"{incassoOnderweg:F2}");

                    table.Cell().Element(ValueStyle).Text("Transaction Fees");
                    table.Cell().Element(ValueStyle).Text($"{transactionFees:F2}");

                    table.Cell().Element(ValueStyle).Text("Other");
                    table.Cell().Element(ValueStyle).Text($"{other:F2}");

                    table.Cell().Element(TotalStyle).Text("Total");
                    table.Cell().Element(TotalStyle).Text($"{total:F2}");

                    static IContainer ValueStyle(IContainer container)
                    {
                        return container.PaddingVertical(5).BorderBottom(1).BorderColor(Colors.Grey.Lighten2);
                    }
                    
                    static IContainer TotalStyle(IContainer container)
                    {
                        return container.PaddingVertical(5).DefaultTextStyle(x => x.SemiBold()).BorderTop(1).BorderColor(Colors.Black);
                    }
                });
            });

            page.Footer().AlignCenter().Text(x =>
            {
                x.Span("Page ");
                x.CurrentPageNumber();
            });
        });
    }).GeneratePdf(pdfFile);

    Console.WriteLine($"  Saved PDF: {pdfFile}");
}

static string SafeFileName(string value)
{
    foreach (var c in Path.GetInvalidFileNameChars())
        value = value.Replace(c, '_');

    return value;
}