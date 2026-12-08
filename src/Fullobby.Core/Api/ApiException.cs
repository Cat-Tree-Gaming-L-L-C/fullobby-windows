using System.Net;

namespace Fullobby.Core.Api;

/// <summary>
/// Raised when an API call returns a non-success status. The message follows the
/// server's wire format ("API error: …" / "Update required: …") so it can be passed
/// straight to <see cref="ApiValidation.FriendlyError"/>. <see cref="StatusCode"/> is
/// the HTTP status when the failure came from a response (null for client-side throws
/// like validation), letting callers distinguish a definitive rejection (e.g. a 400/404
/// "session no longer active") from a transient/unknown failure.
/// </summary>
public sealed class ApiException : Exception
{
    public HttpStatusCode? StatusCode { get; }

    /// <summary>The API's machine-readable <c>code</c> for the failure (e.g.
    /// <c>passkey_required</c>), when its error body carried one; or a client-side code for a
    /// failure raised here.</summary>
    public string? Code { get; }

    public ApiException(string message) : base(message) { }

    public ApiException(string message, string code) : base(message) => Code = code;

    public ApiException(string message, HttpStatusCode statusCode, string? code) : base(message)
    {
        StatusCode = statusCode;
        Code = code;
    }

    public ApiException(string message, HttpStatusCode statusCode) : base(message) => StatusCode = statusCode;
}
