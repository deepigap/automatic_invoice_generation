using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

public static class AzureBillingService
{
    /// <summary>
    /// Downloads the last-month invoice PDF for the configured subscription.
    /// Returns true on success, false on failure. Detailed logs are written via ILogger.
    /// </summary>
    public static async Task<bool> DownloadLastMonthInvoice(
        string accessToken,
        IConfiguration config,
        string outputPath,
        HttpClient client,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        if (logger == null) throw new ArgumentNullException(nameof(logger));
        logger.LogInformation("AzureBillingService: Start DownloadLastMonthInvoice");

        try
        {
            // --- Basic validation ---
            if (string.IsNullOrWhiteSpace(accessToken))
            {
                logger.LogError("Access token is null or empty. Aborting.");
                return false;
            }

            var subscriptionId = config["Azure:SubscriptionId"];
            var billingAccountId = config["Azure:BillingAccountId"]; // optional depending on API used

            if (string.IsNullOrWhiteSpace(subscriptionId))
            {
                logger.LogError("Azure:SubscriptionId missing in configuration.");
                return false;
            }

            // Ensure output path exists
            try
            {
                Directory.CreateDirectory(outputPath);
                logger.LogInformation("Output directory ensured: {outputPath}", outputPath);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to create or verify output directory: {outputPath}", outputPath);
                return false;
            }

            // --- Prepare HttpClient ---
            logger.LogDebug("Setting Bearer token on HttpClient (token not logged).");
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

            // --- Step 1: Fetch billing periods ---
            var billingUrl = $"https://management.azure.com/subscriptions/{subscriptionId}/providers/Microsoft.Billing/billingPeriods?api-version=2020-05-01";
            logger.LogInformation("Fetching billing periods for subscription {subscriptionId}", subscriptionId);
            logger.LogDebug("GET {billingUrl}", billingUrl);

            using var billingResponse = await client.GetAsync(billingUrl, cancellationToken);
            var billingContent = await billingResponse.Content.ReadAsStringAsync(cancellationToken);

            logger.LogDebug("Billing periods response status: {statusCode}", billingResponse.StatusCode);
            if (!billingResponse.IsSuccessStatusCode)
            {
                logger.LogError("Failed to get billing periods. HTTP {status}. Body: {body}",
                    billingResponse.StatusCode, TruncateForLog(billingContent));
                return false;
            }

            using var billingDoc = JsonDocument.Parse(billingContent);
            if (!billingDoc.RootElement.TryGetProperty("value", out var billingPeriodsElement) ||
                billingPeriodsElement.ValueKind != JsonValueKind.Array)
            {
                logger.LogError("Unexpected billing periods JSON structure. 'value' array not found.");
                return false;
            }

            logger.LogInformation("Found {count} billing period entries", billingPeriodsElement.GetArrayLength());

            // --- Step 2: Find last month's billing period id ---
            var lastMonth = DateTime.UtcNow.AddMonths(-1);
            string? invoicePeriodId = null;
            DateTime? foundStartDate = null;

            foreach (var period in billingPeriodsElement.EnumerateArray())
            {
                // Try robust extraction: properties.billingPeriodStartDate
                if (period.TryGetProperty("properties", out var props) &&
                    props.TryGetProperty("billingPeriodStartDate", out var startDateElement) &&
                    startDateElement.ValueKind == JsonValueKind.String &&
                    DateTime.TryParse(startDateElement.GetString(), out var startDate))
                {
                    logger.LogDebug("Examining period: name={name} start={start}",
                        period.TryGetProperty("name", out var nm) ? nm.GetString() : "(no name)", startDate);

                    if (startDate.Month == lastMonth.Month && startDate.Year == lastMonth.Year)
                    {
                        invoicePeriodId = period.TryGetProperty("name", out var nameEl) ? nameEl.GetString() : null;
                        foundStartDate = startDate;
                        logger.LogInformation("Matched billing period for last month: {periodName} (start {start})",
                            invoicePeriodId, foundStartDate);
                        break;
                    }
                }
                else
                {
                    logger.LogDebug("Skipping period entry due to missing properties/billingPeriodStartDate.");
                }
            }

            if (invoicePeriodId == null)
            {
                logger.LogWarning("No billing period found for last month ({month}-{year}).", lastMonth.Month, lastMonth.Year);
                return false;
            }

            // --- Step 3: Request invoice download link ---
            var downloadRequestUrl =
                $"https://management.azure.com/subscriptions/{subscriptionId}/providers/Microsoft.Billing/billingPeriods/{invoicePeriodId}/providers/Microsoft.Billing/invoices/default/download?api-version=2020-05-01";

            logger.LogInformation("Requesting invoice download URL for period {invoicePeriodId}", invoicePeriodId);
            logger.LogDebug("POST {downloadRequestUrl}", downloadRequestUrl);

            using var invoiceResponse = await client.PostAsync(downloadRequestUrl, content: null, cancellationToken);
            var invoiceResponseBody = await invoiceResponse.Content.ReadAsStringAsync(cancellationToken);
            logger.LogDebug("Invoice request response status: {status}, body length: {len}", invoiceResponse.StatusCode, invoiceResponseBody?.Length ?? 0);

            if (!invoiceResponse.IsSuccessStatusCode)
            {
                logger.LogError("Failed to request invoice download URL. HTTP {status}. Body: {body}",
                    invoiceResponse.StatusCode, TruncateForLog(invoiceResponseBody));
                return false;
            }

            using var invoiceDoc = JsonDocument.Parse(invoiceResponseBody);
            if (!invoiceDoc.RootElement.TryGetProperty("downloadUrl", out var downloadUrlElement) ||
                downloadUrlElement.ValueKind != JsonValueKind.String)
            {
                logger.LogError("Download URL not present in invoice response.");
                return false;
            }

            var downloadLink = downloadUrlElement.GetString();
            if (string.IsNullOrWhiteSpace(downloadLink))
            {
                logger.LogError("Download URL is empty.");
                return false;
            }

            logger.LogInformation("Received invoice download URL (not logging the URL for security reasons).");

            // --- Step 4: Download PDF bytes ---
            logger.LogInformation("Downloading invoice PDF bytes...");
            using var invoicePdfResponse = await client.GetAsync(downloadLink, cancellationToken);
            if (!invoicePdfResponse.IsSuccessStatusCode)
            {
                var dlBody = await invoicePdfResponse.Content.ReadAsStringAsync(cancellationToken);
                logger.LogError("Failed to download invoice PDF. HTTP {status}. Body: {body}",
                    invoicePdfResponse.StatusCode, TruncateForLog(dlBody));
                return false;
            }

            var pdfData = await invoicePdfResponse.Content.ReadAsByteArrayAsync(cancellationToken);

            // --- Step 5: Persist file to disk ---
            var safePeriodId = Path.GetFileName(invoicePeriodId ?? "invoice");
            var fileName = $"Invoice-{safePeriodId}.pdf";
            var filePath = Path.Combine(outputPath, fileName);

            logger.LogInformation("Saving invoice to disk: {filePath}", filePath);
            await File.WriteAllBytesAsync(filePath, pdfData, cancellationToken);

            logger.LogInformation("✅ Invoice saved successfully: {filePath} (size {bytes} bytes)", filePath, pdfData.Length);
            return true;
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("Operation cancelled by token.");
            return false;
        }
        catch (JsonException jex)
        {
            logger.LogError(jex, "JSON parsing error while processing billing/invoice responses.");
            return false;
        }
        catch (HttpRequestException hex)
        {
            logger.LogError(hex, "HTTP request failed while fetching billing/invoice data.");
            return false;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unexpected error while downloading invoice.");
            return false;
        }
        finally
        {
            logger.LogInformation("AzureBillingService: End DownloadLastMonthInvoice");
        }
    }

    // small helper to avoid logging huge bodies
    private static string TruncateForLog(string? text, int maxLen = 200)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        return text.Length <= maxLen ? text : text.Substring(0, maxLen) + "...(truncated)";
    }
}
