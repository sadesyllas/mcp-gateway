namespace MCPKoskino.Observability;

/// <summary>Safe outcomes. Never include a provider message or an exception in a diagnostic.</summary>
public enum Outcome
{
    Success, Rejected, Unauthorized, Forbidden, Expired, Unavailable, Timeout, Cancelled, Error, RateLimited, InvalidBearer, InvalidBinding, InvalidScope, InvalidGrant, Uncertain, Stale
}
