using WinBlip.Core.Model;
using WinBlip.Core.Services;

namespace WinBlip.Core.Tests;

public class SecurityCodeTests
{
    [Theory]
    [InlineData("Your verification code is 001234.", "001234")]
    [InlineData("483920 is your Amazon OTP.", "483920")]
    [InlineData("Your Venmo code: 837-291", "837291")]
    [InlineData("Use 123 456 to sign in.", "123456")]
    [InlineData("G-482913", "482913")]
    [InlineData("Code 111111\n@login.example.com #AB12-CD", "AB12-CD")]
    [InlineData("Your security code for card 1234 is 987654", "987654")]
    [InlineData("In 2026 use this PIN: 0456", "0456")]
    [InlineData("Order #12345 shipped", null)]
    [InlineData("Verification link: https://example.com/123456", null)]
    [InlineData("Confirm the charge of $1234.00 on card 5678", null)]
    [InlineData("Call 800-555-1234 for login help", null)]
    [InlineData("Your code is 123456789", null)]
    public void Extracts_only_the_code(string text, string? expected) =>
        Assert.Equal(expected, SecurityCode.Extract(text));

    [Fact]
    public void Offers_are_per_notification_and_expire_relative_to_message_time()
    {
        var now = DateTime.UtcNow;
        var codes = new NotificationCodes();
        var notice = new InboundNotice("chat", "Bank", "Bank", "OTP: 000111", 1, false, now.AddMinutes(-4));
        var first = Assert.IsType<string>(codes.Offer(notice, now));
        var second = Assert.IsType<string>(codes.Offer(notice with { Text = "PIN: 4321", MessageId = 2, SentUtc = now }, now));
        Assert.Equal("000111", codes.Lookup(first, now));
        Assert.Null(codes.Lookup(first, now.AddMinutes(1)));
        Assert.Equal("4321", codes.Lookup(second, now.AddMinutes(1)));
        Assert.Null(new NotificationCodes().Lookup(second, now));
        Assert.Null(codes.Offer(notice, now.AddMinutes(1)));
        Assert.Null(codes.Offer(notice with { IsGroup = true }, now));
        Assert.Null(codes.Offer(notice with { Text = "See you at noon" }, now));
    }
}
