using System;
using Raven.Client.Documents.Session;

namespace RaccoonBlog.Web.Infrastructure.OAuth;

public enum OAuthTicketKind
{
    Code,
    AccessToken,
    RefreshToken
}

/// <summary>An authorization code or a token. The value the client holds is the document id without the prefix.</summary>
public class OAuthTicket
{
    public const string IdPrefix = "OAuthTickets/";

    public string Id { get; set; }
    public OAuthTicketKind Kind { get; set; }
    public string ClientId { get; set; }
    public string UserId { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }

    // only for OAuthTicketKind.Code
    public string RedirectUri { get; set; }
    public string CodeChallenge { get; set; }

    public string Value => Id[IdPrefix.Length..];

    public static OAuthTicket Create(IDocumentSession session, OAuthTicketKind kind, string clientId, string userId, TimeSpan lifetime)
    {
        var ticket = new OAuthTicket
        {
            Id = IdPrefix + Guid.NewGuid().ToString("N"),
            Kind = kind,
            ClientId = clientId,
            UserId = userId,
            ExpiresAt = DateTimeOffset.UtcNow + lifetime
        };
        session.Store(ticket);
        session.Advanced.GetMetadataFor(ticket)["@expires"] = ticket.ExpiresAt.UtcDateTime.ToString("o");
        return ticket;
    }

    public static OAuthTicket Load(IDocumentSession session, OAuthTicketKind kind, string value)
    {
        if (string.IsNullOrEmpty(value))
            return null;

        // expired documents stay until the next expiration run, so the date is checked here as well
        var ticket = session.Load<OAuthTicket>(IdPrefix + value);
        return ticket?.Kind == kind && ticket.ExpiresAt > DateTimeOffset.UtcNow ? ticket : null;
    }
}
