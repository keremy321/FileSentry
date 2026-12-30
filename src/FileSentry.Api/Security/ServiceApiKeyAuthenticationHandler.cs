using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Storage;
using FileSentry.Api.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace FileSentry.Api.Security;

public sealed class ServiceApiKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> schemeOptions,
    ILoggerFactory loggerFactory,
    UrlEncoder encoder,
    IOptions<ServiceAuthenticationOptions> serviceOptions,
    FileSentryDbContext dbContext,
    SharedDatabaseCheck databaseCheck,
    RepeatedWarningFilter warningFilter)
    : AuthenticationHandler<AuthenticationSchemeOptions>(
        schemeOptions,
        loggerFactory,
        encoder)
{
    private const string FailureMessage = "Invalid service credential.";

    // The handler exists once for each request.
    private bool _isWrongKey;
    private Exception? _databaseFailure;

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        ServiceAuthenticationOptions configuredOptions = serviceOptions.Value;
        if (!configuredOptions.Enabled)
        {
            return AuthenticateResult.NoResult();
        }

        StringValues suppliedValues = Request.Headers[ServiceAuthenticationDefaults.HeaderName];
        if (suppliedValues.Count == 0)
        {
            return AuthenticateResult.NoResult();
        }

        string? suppliedKey = suppliedValues.Count == 1 ? suppliedValues[0] : null;
        if (!IsValidCredential(suppliedKey, configuredOptions.ApiKey))
        {
            _isWrongKey = true;
            return AuthenticateResult.Fail(FailureMessage);
        }

        bool identityExists;
        try
        {
            identityExists = await ServiceIdentityProvisioner.ExistsAsync(
                dbContext,
                configuredOptions.ServiceId,
                Context.RequestAborted);
        }
        catch (Exception exception) when (
            DatabaseUnavailableMiddleware.IsUnavailable(exception)
            && !Context.RequestAborted.IsCancellationRequested)
        {
            // Not authenticated, like a wrong key. The answer is given below. ASP.NET Core logs this message for each
            // request, so another one would show which requests had the right key.
            _databaseFailure = exception;
            return AuthenticateResult.Fail(FailureMessage);
        }

        if (!identityExists)
        {
            return AuthenticateResult.Fail(FailureMessage);
        }

        Claim[] claims =
        [
            new(JwtRegisteredClaimNames.Sub, configuredOptions.ServiceId.ToString()),
            new(ClaimTypes.NameIdentifier, configuredOptions.ServiceId.ToString()),
            new(ClaimTypes.Name, configuredOptions.ServiceName),
            new(ServiceAuthenticationDefaults.ActorTypeClaim,
                ServiceAuthenticationDefaults.ActorType)
        ];
        var identity = new ClaimsIdentity(claims, ServiceAuthenticationDefaults.Scheme);
        var principal = new ClaimsPrincipal(identity);
        return AuthenticateResult.Success(new AuthenticationTicket(
            principal,
            ServiceAuthenticationDefaults.Scheme));
    }

    // Only endpoints that need authentication get here. While the database cannot be used, a wrong key gets the
    // same answer as the right one.
    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Exception? failure = _isWrongKey
            ? await databaseCheck.GetFailureAsync(Context.RequestAborted)
            : _databaseFailure;
        if (failure is not null && DatabaseUnavailableMiddleware.IsUnavailable(failure))
        {
            await DatabaseUnavailableMiddleware.RejectAsync(Context, failure, warningFilter, Logger);
            return;
        }

        await base.HandleChallengeAsync(properties);
    }

    private static bool IsValidCredential(string? suppliedKey, string configuredKey)
    {
        if (suppliedKey is null
            || suppliedKey.Length > ServiceAuthenticationOptions.MaximumApiKeyLength)
        {
            return false;
        }

        byte[] suppliedHash = SHA256.HashData(Encoding.UTF8.GetBytes(suppliedKey));
        byte[] configuredHash = SHA256.HashData(Encoding.UTF8.GetBytes(configuredKey));
        try
        {
            return CryptographicOperations.FixedTimeEquals(suppliedHash, configuredHash);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(suppliedHash);
            CryptographicOperations.ZeroMemory(configuredHash);
        }
    }
}
