namespace Full_Metal_Paintball_Carmagnola.Models;
public sealed record TelegramAdminMatch(Guid Id,string Category,string Formula,DateTimeOffset Start,int Duration,decimal Price,int Count,int Capacity,string Status,int? BookingId,int Waiting,short ListinoId=0,IReadOnlyList<TelegramBookingCandidate>? Candidates=null);
public sealed record TelegramBookingCandidate(int Id,string Reference);
public sealed record TelegramAdminPage(bool Ready,IReadOnlyList<TelegramAdminMatch> Matches,int PendingNotifications,int FailedNotifications);

public sealed record TelegramAdminUser(long Id,bool Blocked,DateTimeOffset CreatedAt,int OpenCommitments);
