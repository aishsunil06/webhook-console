using WebhookConsole.Core;
using Xunit;

namespace WebhookConsole.Tests;

public class SigningTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);
    private const string Secret = "whsec_test";
    private const string Body = """{"topic":"demand.updated","data":{"n":1}}""";

    [Fact]
    public void Verifies_a_signature_it_produced()
    {
        var sig = Signing.Sign(Secret, Body, T0);
        Assert.True(Signing.Verify(Secret, Body, T0, sig, TimeSpan.FromMinutes(5), T0));
    }

    [Fact]
    public void Rejects_a_body_changed_after_signing()
    {
        var sig = Signing.Sign(Secret, Body, T0);
        Assert.False(Signing.Verify(Secret, Body + " ", T0, sig, TimeSpan.FromMinutes(5), T0));
    }

    [Fact]
    public void Rejects_the_wrong_secret()
    {
        var sig = Signing.Sign(Secret, Body, T0);
        Assert.False(Signing.Verify("whsec_other", Body, T0, sig, TimeSpan.FromMinutes(5), T0));
    }

    [Fact]
    public void Rejects_a_replay_outside_the_tolerance_window()
    {
        var sig = Signing.Sign(Secret, Body, T0);
        var later = T0.AddMinutes(6);
        Assert.False(Signing.Verify(Secret, Body, T0, sig, TimeSpan.FromMinutes(5), later));
        // and still accepts it inside the window
        Assert.True(Signing.Verify(Secret, Body, T0, sig, TimeSpan.FromMinutes(5), T0.AddMinutes(4)));
    }

    [Fact]
    public void Binds_the_timestamp_into_the_signature()
    {
        // Lifting a valid signature onto a fresh timestamp must not verify,
        // which is the property that makes the freshness window meaningful.
        var sig = Signing.Sign(Secret, Body, T0);
        var fresh = T0.AddMinutes(1);
        Assert.False(Signing.Verify(Secret, Body, fresh, sig, TimeSpan.FromMinutes(5), fresh));
    }
}
