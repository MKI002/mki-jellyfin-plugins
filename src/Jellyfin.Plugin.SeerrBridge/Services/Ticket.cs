using System;

namespace Jellyfin.Plugin.SeerrBridge.Services;

public record Ticket(Guid UserId, string User, DateTime ValidUntil);
