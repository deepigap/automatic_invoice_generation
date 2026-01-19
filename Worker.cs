using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

public class Worker : BackgroundService
{
    private readonly ILogger<Worker> _logger;
    private readonly IConfiguration _config;
    private readonly AzureAuthService _authService;
    private readonly IHttpClientFactory _clientFactory;
    private readonly int _intervalInHours;
    private readonly string _invoicePath;

    public Worker(ILogger<Worker> logger, IConfiguration config, AzureAuthService authService, IHttpClientFactory clientFactory)
    {
        _logger = logger;
        _config = config;
        _authService = authService;
        _clientFactory = clientFactory;

        _intervalInHours = config.GetValue<int>("Scheduler:IntervalInHours", 1); // default 1 hour
        _invoicePath = config["Azure:InvoiceDownloadPath"] ?? Path.Combine(AppContext.BaseDirectory, "Invoices");

        _logger.LogInformation("Worker initialized with Interval: {interval} hours, Invoice Path: {path}",
            _intervalInHours, _invoicePath);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            Directory.CreateDirectory(_invoicePath);
            _logger.LogInformation("Invoice directory ensured at: {path}", _invoicePath);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create invoice directory at {path}", _invoicePath);
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            _logger.LogInformation("Starting invoice fetch cycle at: {time}", DateTimeOffset.Now);

            try
            {
                var token = await _authService.GetAccessTokenAsync();
                if (string.IsNullOrEmpty(token))
                {
                    _logger.LogError("Token retrieval failed. Skipping invoice fetch.");
                }
                else
                {
                    _logger.LogDebug("Token retrieved successfully. Proceeding to fetch invoice.");

                    bool success = await AzureBillingService.DownloadLastMonthInvoice(
                        token, _config, _invoicePath, _clientFactory.CreateClient(), _logger
                    );

                    if (success)
                        _logger.LogInformation("Invoice fetched successfully at {time}.", DateTimeOffset.Now);
                    else
                        _logger.LogWarning("Invoice fetch attempt failed at {time}.", DateTimeOffset.Now);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "An unexpected error occurred during invoice fetch cycle.");
            }

            _logger.LogDebug("Next invoice fetch scheduled after {interval} hours.", _intervalInHours);

            try
            {
                await Task.Delay(TimeSpan.FromHours(_intervalInHours), stoppingToken);
            }
            catch (TaskCanceledException)
            {
                _logger.LogInformation("Worker stopping gracefully due to cancellation request.");
            }
        }
    }
}
