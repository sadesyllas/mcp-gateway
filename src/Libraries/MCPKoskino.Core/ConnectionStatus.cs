namespace MCPKoskino.Core;

/// <summary>Owner-visible connection metadata. An expired row never confers access.</summary>
public sealed record ConnectionStatus(GrantSnapshot? Grant, bool Expired, bool LoginPending);
