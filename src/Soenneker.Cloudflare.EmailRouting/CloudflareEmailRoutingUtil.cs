using Microsoft.Extensions.Logging;
using Soenneker.Cloudflare.EmailRouting.Abstract;
using Soenneker.Cloudflare.OpenApiClient.Models;
using Soenneker.Cloudflare.Utils.Client.Abstract;
using Soenneker.Extensions.Task;
using Soenneker.Extensions.ValueTask;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Cloudflare.OpenApiClient;

namespace Soenneker.Cloudflare.EmailRouting;

/// <inheritdoc cref="ICloudflareEmailRoutingUtil" />
public sealed class CloudflareEmailRoutingUtil : ICloudflareEmailRoutingUtil
{
    private readonly ICloudflareClientUtil _clientUtil;
    private readonly ILogger<CloudflareEmailRoutingUtil> _logger;

    public CloudflareEmailRoutingUtil(ICloudflareClientUtil clientUtil, ILogger<CloudflareEmailRoutingUtil> logger)
    {
        _clientUtil = clientUtil;
        _logger = logger;
    }

    public async ValueTask<string?> GetDestinationAddressIdByEmail(string accountIdentifier, string email, CancellationToken cancellationToken = default)
    {
        if (_logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("Getting destination address ID for email '{Email}' on account '{Account}'", email, accountIdentifier);
        EmailDestinationAddressesResponseCollection? addresses = await ReadAddresses(accountIdentifier, email, cancellationToken).NoSync();
        EmailAddresses? address = addresses?.Result?.FirstOrDefault(a => a.Email?.Equals(email, StringComparison.OrdinalIgnoreCase) == true);
        return address?.Id;
    }

    public async ValueTask<EmailDestinationAddressResponseSingle?> AddDestinationAddress(string accountIdentifier, string email, CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Adding destination address '{Email}' to account '{Account}'", email, accountIdentifier);
        CloudflareOpenApiClient client = await _clientUtil.Get(cancellationToken).NoSync();
        var body = new EmailCreateDestinationAddressProperties
        {
            Email = email
        };
        return await client.Accounts[accountIdentifier].Email.Routing.Addresses.PostAsync(body, null, cancellationToken).NoSync();
    }

    public async ValueTask<EmailDestinationAddressResponseSingle?> RemoveDestinationAddress(string accountIdentifier, string destinationAddressId, CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Removing destination address ID '{Id}' from account '{Account}'", destinationAddressId, accountIdentifier);
        CloudflareOpenApiClient client = await _clientUtil.Get(cancellationToken).NoSync();
        return await client.Accounts[accountIdentifier].Email.Routing.Addresses[destinationAddressId].DeleteAsync(cancellationToken: cancellationToken).NoSync();
    }

    public ValueTask<EmailDestinationAddressesResponseCollection?> ListDestinationAddresses(string accountIdentifier, CancellationToken cancellationToken = default) =>
        ReadAddresses(accountIdentifier, null, cancellationToken);

    private async ValueTask<EmailDestinationAddressesResponseCollection?> ReadAddresses(string accountIdentifier, string? email, CancellationToken cancellationToken)
    {
        if (_logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("Listing destination addresses for account '{Account}'", accountIdentifier);
        CloudflareOpenApiClient client = await _clientUtil.Get(cancellationToken).NoSync();
        var addresses = client.Accounts[accountIdentifier].Email.Routing.Addresses;
        EmailDestinationAddressesResponseCollection? combined = null;
        var page = 1;

        while (true)
        {
            EmailDestinationAddressesResponseCollection? response = await addresses.GetAsync(config =>
            {
                config.QueryParameters.Page = page;
                config.QueryParameters.PerPage = 50;
            }, cancellationToken).NoSync();

            if (response is null)
                return combined;

            if (email != null)
            {
                if (response.Result != null)
                    foreach (EmailAddresses address in response.Result)
                        if (email.Equals(address.Email, StringComparison.OrdinalIgnoreCase))
                            return response;
            }
            else if (combined is null)
            {
                combined = response;
            }
            else if (response.Result is { Count: > 0 })
            {
                combined.Result ??= [];
                combined.Result.AddRange(response.Result);
            }

            int resultCount = response.Result?.Count ?? 0;
            double? totalPages = response.ResultInfo?.TotalPages;

            if (totalPages.HasValue ? page >= totalPages.Value : resultCount < 50)
                return combined;

            page++;
        }
    }

    public async ValueTask<EmailRuleResponseSingle?> CreateCustomAddressWithEmail(string accountIdentifier, string zoneIdentifier, string customEmail, string destinationEmail, CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Creating custom address '{Custom}' -> '{Dest}' in zone '{Zone}'", customEmail, destinationEmail, zoneIdentifier);
        string? destinationAddressId = await GetDestinationAddressIdByEmail(accountIdentifier, destinationEmail, cancellationToken).NoSync();

        if (destinationAddressId == null)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug("Destination email '{Dest}' not found, creating it...", destinationEmail);
            EmailDestinationAddressResponseSingle? newDestination = await AddDestinationAddress(accountIdentifier, destinationEmail, cancellationToken).NoSync();
            destinationAddressId = newDestination?.Result?.Id;

            if (destinationAddressId == null)
            {
                _logger.LogError("Failed to create destination address for '{Dest}'", destinationEmail);
                throw new InvalidOperationException($"Failed to create destination address for {destinationEmail}");
            }
        }

        return await CreateCustomAddress(zoneIdentifier, customEmail, destinationEmail, cancellationToken).NoSync();
    }

    public async ValueTask<EmailRuleResponseSingle?> CreateCustomAddress(string zoneIdentifier, string customEmail, string destinationEmail, CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Creating custom routing rule for '{Custom}' to destination email '{Dest}' in zone '{Zone}'", customEmail, destinationEmail, zoneIdentifier);
        CloudflareOpenApiClient client = await _clientUtil.Get(cancellationToken).NoSync();
        var body = new EmailCreateRuleProperties
        {
            Name = customEmail,
            Enabled = true,
            Actions =
            [
                new EmailRuleAction
                {
                    Type = EmailRuleActionType.Forward,
                    Value = [destinationEmail]
                }
            ],
            Matchers =
            [
                new EmailRuleMatcher
                {
                    Type = EmailRuleMatcherType.Literal,
                    Field = ToField.To,
                    Value = customEmail
                }
            ]
        };
        return await client.Zones[zoneIdentifier].Email.Routing.Rules.PostAsync(body, null, cancellationToken).NoSync();
    }

    public async ValueTask<EmailRuleResponseSingle?> RemoveCustomAddress(string zoneIdentifier, string ruleId, CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Removing routing rule ID '{RuleId}' from zone '{Zone}'", ruleId, zoneIdentifier);
        CloudflareOpenApiClient client = await _clientUtil.Get(cancellationToken).NoSync();
        return await client.Zones[zoneIdentifier].Email.Routing.Rules[ruleId].DeleteAsync(cancellationToken: cancellationToken).NoSync();
    }

    public async ValueTask<EmailRulesResponseCollection?> ListRoutingRules(string zoneIdentifier, CancellationToken cancellationToken = default)
    {
        if (_logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("Listing routing rules for zone '{Zone}'", zoneIdentifier);
        CloudflareOpenApiClient client = await _clientUtil.Get(cancellationToken).NoSync();
        return await client.Zones[zoneIdentifier].Email.Routing.Rules.GetAsync(cancellationToken: cancellationToken).NoSync();
    }

    public async ValueTask<bool> SetupEmailRoutingDns(string zoneIdentifier, CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Setting up DNS records for email routing in zone '{Zone}'", zoneIdentifier);
        
        try
        {
            CloudflareOpenApiClient client = await _clientUtil.Get(cancellationToken).NoSync();
            
            // Get the zone details to get the zone name
            Zones0Get200Response? zone = await client.Zones[zoneIdentifier].GetAsync(cancellationToken: cancellationToken).NoSync();
            if (zone?.Result?.Name == null)
            {
                _logger.LogError("Failed to get zone details for {Zone}", zoneIdentifier);
                return false;
            }

            // Enable email routing using the dedicated endpoint
            var body = new EmailEmailSettingDnsRequestBody
            {
                Name = zone.Result.Name
            };

            EmailEmailSettingsResponseSingle? response = await client.Zones[zoneIdentifier].Email.Routing.Dns.PostAsync(body, null, cancellationToken).NoSync();
            
            if (response?.Success != true)
            {
                _logger.LogError("Failed to enable email routing for zone {Zone}", zoneIdentifier);
                return false;
            }

            _logger.LogInformation("Successfully enabled email routing for zone {Zone}", zoneIdentifier);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to enable email routing for zone {Zone}", zoneIdentifier);
            return false;
        }
    }

    public async ValueTask<bool> DisableEmailRouting(string zoneIdentifier, CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Disabling email routing in zone '{Zone}'", zoneIdentifier);
        
        try
        {
            CloudflareOpenApiClient client = await _clientUtil.Get(cancellationToken).NoSync();
            
            // Get the zone details to get the zone name
            Zones0Get200Response? zone = await client.Zones[zoneIdentifier].GetAsync(cancellationToken: cancellationToken).NoSync();
            if (zone?.Result?.Name == null)
            {
                _logger.LogError("Failed to get zone details for {Zone}", zoneIdentifier);
                return false;
            }

            // Disable email routing using the dedicated endpoint
            var body = new EmailEmailSettingDnsRequestBody
            {
                Name = zone.Result.Name
            };

            await client.Zones[zoneIdentifier].Email.Routing.Dns.DeleteAsync(body, null, cancellationToken).NoSync();
            
            _logger.LogInformation("Successfully disabled email routing for zone {Zone}", zoneIdentifier);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to disable email routing for zone {Zone}", zoneIdentifier);
            return false;
        }
    }
}
