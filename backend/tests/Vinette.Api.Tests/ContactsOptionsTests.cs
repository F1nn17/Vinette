using System.ComponentModel.DataAnnotations;
using Vinette.Api.Configuration;

namespace Vinette.Api.Tests;

public sealed class ContactsOptionsTests
{
    private static bool Valid(ContactsOptions options) => Validator.TryValidateObject(options, new ValidationContext(options), [], validateAllProperties: true);

    [Fact]
    public void Off_Needs_Nothing() => Assert.True(Valid(new ContactsOptions()));

    [Theory]
    [InlineData("https://dav.example.org/{user}/", true)]
    [InlineData("http://localhost:5232/{user}/", true)]
    [InlineData("http://127.0.0.1:5232/", true)]
    [InlineData("http://dav.example.org/", false)]
    [InlineData("https://user:pw@dav.example.org/", false)]
    [InlineData("dav.example.org", false)]
    [InlineData("", false)]
    public void The_Address_Must_Be_Https_Or_This_Machine(string url, bool valid) =>
        Assert.Equal(valid, Valid(new ContactsOptions { Enabled = true, Url = url }));

    [Fact]
    public void The_Timeout_Is_Bounded() =>
        Assert.False(Valid(new ContactsOptions { Enabled = true, Url = "https://dav.example.org/", Timeout = TimeSpan.FromMinutes(5) }));
}
