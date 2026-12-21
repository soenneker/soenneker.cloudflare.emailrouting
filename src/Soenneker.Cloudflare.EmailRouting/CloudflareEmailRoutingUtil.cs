using Microsoft.Extensions.Logging;
using Soenneker.Cloudflare.EmailRouting.Abstract;
using Soenneker.Cloudflare.OpenApiClient.Models;
using Soenneker.Cloudflare.Utils.Client.Abstract;
using Soenneker.Extensions.Task;
using Soenneker.Extensions.ValueTask;
using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Cloudflare.OpenApiClient;

namespace Soenneker.Cloudflare.EmailRouting;

/// <inheritdoc cref="ICloudflareEmailRoutingUtil" />
public sealed class CloudflareEmailRoutingUtil : ICloudflareEmailRoutingUtil
{
    private static readonly Action<ILogger, string?, string?, Exception?> _logGetDestinationAddressIdByEmailDebug =
        LoggerMessage.Define<string?, string?>(LogLevel.Debug, default, "Getting destination address ID for email '{Email}' on account '{Account}'");

    private static readonly Action<ILogger, string?, string?, Exception?> _logAddDestinationAddress =
        LoggerMessage.Define<string?, string?>(LogLevel.Information, default, "Adding destination address '{Email}' to account '{Account}'");

    private static readonly Action<ILogger, string?, string?, Exception?> _logRemoveDestinationAddress =
        LoggerMessage.Define<string?, string?>(LogLevel.Information, default, "Removing destination address ID '{Id}' from account '{Account}'");

    private static readonly Action<ILogger, string?, Exception?> _logReadAddressesDebug =
        LoggerMessage.Define<string?>(LogLevel.Debug, default, "Listing destination addresses for account '{Account}'");

    private static readonly Action<ILogger, string?, string?, string?, Exception?> _logCreateCustomAddressWithEmail =
        LoggerMessage.Define<string?, string?, string?>(LogLevel.Information, default, "Creating custom address '{Custom}' -> '{Dest}' in zone '{Zone}'");

    private static readonly Action<ILogger, string?, Exception?> _logCreateCustomAddressWithEmailDebug =
        LoggerMessage.Define<string?>(LogLevel.Debug, default, "Destination email '{Dest}' not found, creating it...");

    private static readonly Action<ILogger, string?, Exception?> _logCreateCustomAddressWithEmailFailed =
        LoggerMessage.Define<string?>(LogLevel.Error, default, "Failed to create destination address for '{Dest}'");

    private static readonly Action<ILogger, string?, string?, string?, Exception?> _logCreateCustomAddress =
        LoggerMessage.Define<string?, string?, string?>(LogLevel.Information, default, "Creating custom routing rule for '{Custom}' to destination email '{Dest}' in zone '{Zone}'");

    private static readonly Action<ILogger, string?, string?, Exception?> _logRemoveCustomAddress =
        LoggerMessage.Define<string?, string?>(LogLevel.Information, default, "Removing routing rule ID '{RuleId}' from zone '{Zone}'");

    private static readonly Action<ILogger, string?, Exception?> _logListRoutingRulesDebug =
        LoggerMessage.Define<string?>(LogLevel.Debug, default, "Listing routing rules for zone '{Zone}'");

    private static readonly Action<ILogger, string?, Exception?> _logSetupEmailRoutingDns =
        LoggerMessage.Define<string?>(LogLevel.Information, default, "Setting up DNS records for email routing in zone '{Zone}'");

    private static readonly Action<ILogger, string?, Exception?> _logSetupEmailRoutingDnsFailed =
        LoggerMessage.Define<string?>(LogLevel.Error, default, "Failed to get zone details for {Zone}");

    private static readonly Action<ILogger, string?, Exception?> _logSetupEmailRoutingDnsFailedFailed =
        LoggerMessage.Define<string?>(LogLevel.Error, default, "Failed to enable email routing for zone {Zone}");

    private static readonly Action<ILogger, string?, Exception?> _logSetupEmailRoutingDnsSucceeded =
        LoggerMessage.Define<string?>(LogLevel.Information, default, "Successfully enabled email routing for zone {Zone}");

    private static readonly Action<ILogger, string?, Exception?> _logDisableEmailRouting =
        LoggerMessage.Define<string?>(LogLevel.Information, default, "Disabling email routing in zone '{Zone}'");

    private static readonly Action<ILogger, string?, Exception?> _logDisableEmailRoutingSucceeded =
        LoggerMessage.Define<string?>(LogLevel.Information, default, "Successfully disabled email routing for zone {Zone}");

    private static readonly Action<ILogger, string?, Exception?> _logDisableEmailRoutingFailed =
        LoggerMessage.Define<string?>(LogLevel.Error, default, "Failed to disable email routing for zone {Zone}");

    private readonly ICloudflareClientUtil _clientUtil;
    private readonly ILogger<CloudflareEmailRoutingUtil> _logger;

    public CloudflareEmailRoutingUtil(ICloudflareClientUtil clientUtil, ILogger<CloudflareEmailRoutingUtil> logger)
    {
        _clientUtil = clientUtil;
        _logger = logger;
    }

    public async ValueTask<string?> GetDestinationAddressIdByEmail(string accountIdentifier, string email, CancellationToken cancellationToken = default)
    {
        _logGetDestinationAddressIdByEmailDebug(_logger, email, accountIdentifier, null);
        EmailDestinationAddressesResponseCollection? addresses = await ReadAddresses(accountIdentifier, email, cancellationToken).NoSync();
        if (addresses?.Result is { } results && email is not null)
        {
            foreach (EmailAddresses address in CollectionsMarshal.AsSpan(results))
            {
                if (address.Email is { } candidate && candidate.Length == email.Length && candidate.Equals(email, StringComparison.OrdinalIgnoreCase))
                    return address.Id;
            }
        }

        return null;
    }

    public async ValueTask<EmailDestinationAddressResponseSingle?> AddDestinationAddress(string accountIdentifier, string email, CancellationToken cancellationToken = default)
    {
        _logAddDestinationAddress(_logger, email, accountIdentifier, null);
        CloudflareOpenApiClient client = await _clientUtil.Get(cancellationToken).NoSync();
        var body = new EmailCreateDestinationAddressProperties
        {
            Email = email
        };
        return await client.Accounts[accountIdentifier].Email.Routing.Addresses.PostAsync(body, null, cancellationToken).NoSync();
    }

    public async ValueTask<EmailDestinationAddressResponseSingle?> RemoveDestinationAddress(string accountIdentifier, string destinationAddressId, CancellationToken cancellationToken = default)
    {
        _logRemoveDestinationAddress(_logger, destinationAddressId, accountIdentifier, null);
        CloudflareOpenApiClient client = await _clientUtil.Get(cancellationToken).NoSync();
        return await client.Accounts[accountIdentifier].Email.Routing.Addresses[destinationAddressId].DeleteAsync(cancellationToken: cancellationToken).NoSync();
    }

    public ValueTask<EmailDestinationAddressesResponseCollection?> ListDestinationAddresses(string accountIdentifier, CancellationToken cancellationToken = default) =>
        ReadAddresses(accountIdentifier, null, cancellationToken);

    private async ValueTask<EmailDestinationAddressesResponseCollection?> ReadAddresses(string accountIdentifier, string? email, CancellationToken cancellationToken)
    {
        _logReadAddressesDebug(_logger, accountIdentifier, null);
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
        _logCreateCustomAddressWithEmail(_logger, customEmail, destinationEmail, zoneIdentifier, null);
        string? destinationAddressId = await GetDestinationAddressIdByEmail(accountIdentifier, destinationEmail, cancellationToken).NoSync();

        if (destinationAddressId == null)
        {
            _logCreateCustomAddressWithEmailDebug(_logger, destinationEmail, null);
            EmailDestinationAddressResponseSingle? newDestination = await AddDestinationAddress(accountIdentifier, destinationEmail, cancellationToken).NoSync();
            destinationAddressId = newDestination?.Result?.Id;

            if (destinationAddressId == null)
            {
                _logCreateCustomAddressWithEmailFailed(_logger, destinationEmail, null);
                throw new InvalidOperationException($"Failed to create destination address for {destinationEmail}");
            }
        }

        return await CreateCustomAddress(zoneIdentifier, customEmail, destinationEmail, cancellationToken).NoSync();
    }

    public async ValueTask<EmailRuleResponseSingle?> CreateCustomAddress(string zoneIdentifier, string customEmail, string destinationEmail, CancellationToken cancellationToken = default)
    {
        _logCreateCustomAddress(_logger, customEmail, destinationEmail, zoneIdentifier, null);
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
        _logRemoveCustomAddress(_logger, ruleId, zoneIdentifier, null);
        CloudflareOpenApiClient client = await _clientUtil.Get(cancellationToken).NoSync();
        return await client.Zones[zoneIdentifier].Email.Routing.Rules[ruleId].DeleteAsync(cancellationToken: cancellationToken).NoSync();
    }

    public async ValueTask<EmailRulesResponseCollection?> ListRoutingRules(string zoneIdentifier, CancellationToken cancellationToken = default)
    {
        _logListRoutingRulesDebug(_logger, zoneIdentifier, null);
        CloudflareOpenApiClient client = await _clientUtil.Get(cancellationToken).NoSync();
        return await client.Zones[zoneIdentifier].Email.Routing.Rules.GetAsync(cancellationToken: cancellationToken).NoSync();
    }

    public async ValueTask<bool> SetupEmailRoutingDns(string zoneIdentifier, CancellationToken cancellationToken = default)
    {
        _logSetupEmailRoutingDns(_logger, zoneIdentifier, null);
        
        try
        {
            CloudflareOpenApiClient client = await _clientUtil.Get(cancellationToken).NoSync();
            
            // Get the zone details to get the zone name
            Zones0Get200Response? zone = await client.Zones[zoneIdentifier].GetAsync(cancellationToken: cancellationToken).NoSync();
            if (zone?.Result?.Name == null)
            {
                _logSetupEmailRoutingDnsFailed(_logger, zoneIdentifier, null);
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
                _logSetupEmailRoutingDnsFailedFailed(_logger, zoneIdentifier, null);
                return false;
            }

            _logSetupEmailRoutingDnsSucceeded(_logger, zoneIdentifier, null);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logSetupEmailRoutingDnsFailedFailed(_logger, zoneIdentifier, ex);
            return false;
        }
    }

    public async ValueTask<bool> DisableEmailRouting(string zoneIdentifier, CancellationToken cancellationToken = default)
    {
        _logDisableEmailRouting(_logger, zoneIdentifier, null);
        
        try
        {
            CloudflareOpenApiClient client = await _clientUtil.Get(cancellationToken).NoSync();
            
            // Get the zone details to get the zone name
            Zones0Get200Response? zone = await client.Zones[zoneIdentifier].GetAsync(cancellationToken: cancellationToken).NoSync();
            if (zone?.Result?.Name == null)
            {
                _logSetupEmailRoutingDnsFailed(_logger, zoneIdentifier, null);
                return false;
            }

            // Disable email routing using the dedicated endpoint
            var body = new EmailEmailSettingDnsRequestBody
            {
                Name = zone.Result.Name
            };

            await client.Zones[zoneIdentifier].Email.Routing.Dns.DeleteAsync(body, null, cancellationToken).NoSync();
            
            _logDisableEmailRoutingSucceeded(_logger, zoneIdentifier, null);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logDisableEmailRoutingFailed(_logger, zoneIdentifier, ex);
            return false;
        }
    }
}
