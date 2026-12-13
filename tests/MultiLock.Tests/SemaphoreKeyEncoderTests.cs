using Shouldly;
using Xunit;

namespace MultiLock.Tests;

/// <summary>
/// Tests for the encoding of runtime keys into semaphore names.
/// </summary>
public class SemaphoreKeyEncoderTests
{
    [Theory]
    [InlineData("123", "orders.123")]
    [InlineData("order-123", "orders.order-123")]
    [InlineData("order_abc", "orders.order_abc")]
    [InlineData("3f2504e0-4f89-11d3-9a0c-0305e82c3301", "orders.3f2504e0-4f89-11d3-9a0c-0305e82c3301")]
    public void Encode_KeyWithSafeCharacters_ShouldKeepTheKey(string key, string expected)
    {
        SemaphoreKeyEncoder.Encode("orders", key).ShouldBe(expected);
    }

    [Theory]
    [InlineData("order:123", "orders.order.3a123")]
    [InlineData("a.b", "orders.a.2eb")]
    [InlineData("a b", "orders.a.20b")]
    [InlineData("tenant/42", "orders.tenant.2f42")]
    [InlineData("æ", "orders..c3.a6")]
    [InlineData("Order-ABC", "orders..4frder-.41.42.43")]
    public void Encode_KeyWithOtherCharacters_ShouldEscapeEachUtf8Byte(string key, string expected)
    {
        SemaphoreKeyEncoder.Encode("orders", key).ShouldBe(expected);
    }

    [Theory]
    [InlineData("order:123")]
    [InlineData("a.b")]
    [InlineData("..")]
    [InlineData("../../etc")]
    [InlineData("e-post: ola.nordmann@example.no")]
    [InlineData("日本語のキー")]
    [InlineData("emoji 🔒")]
    public void Encode_AnyKey_ShouldGiveAValidSemaphoreName(string key)
    {
        string name = SemaphoreKeyEncoder.Encode("orders", key);

        Should.NotThrow(() => ParameterValidation.ValidateSemaphoreName(name));
        name.ShouldStartWith("orders.");
    }

    [Fact]
    public void Encode_KeysThatOnlyDifferInEscapedCharacters_ShouldGiveDifferentNames()
    {
        // A naive encoding that replaces unsafe characters with one safe character would give these keys one name.
        string[] keys = ["order:1", "order_1", "order-1", "order.1", "order 1", "order.3a1", "order.2e1", "order.3A1"];

        string[] names = keys.Select(key => SemaphoreKeyEncoder.Encode("orders", key)).ToArray();

        names.Distinct().Count().ShouldBe(keys.Length);
    }

    [Theory]
    [InlineData("order-a", "Order-A")]
    [InlineData("order-a", "ORDER-A")]
    [InlineData("abc", "aBc")]
    [InlineData("3f2504e0-4f89-11d3-9a0c-0305e82c3301", "3F2504E0-4F89-11D3-9A0C-0305E82C3301")]
    public void Encode_KeysThatOnlyDifferInCase_ShouldGiveNamesThatDifferAlsoWithoutCase(string first, string second)
    {
        // SQL Server (case-insensitive collation) and the File System provider on Windows and macOS compare
        // names without case. The names must differ also there.
        string firstName = SemaphoreKeyEncoder.Encode("orders", first);
        string secondName = SemaphoreKeyEncoder.Encode("orders", second);

        string.Equals(firstName, secondName, StringComparison.OrdinalIgnoreCase).ShouldBeFalse();
    }

    [Theory]
    [InlineData("Order-ABC")]
    [InlineData("ÆØÅ æøå")]
    [InlineData("Ω")]
    [InlineData("order:123")]
    public void Encode_AnyKey_ShouldGiveANameWithoutCapitalLetters(string key)
    {
        string name = SemaphoreKeyEncoder.Encode("orders", key);

        name.ShouldBe(name.ToLowerInvariant());
    }

    [Fact]
    public void Encode_LongKeyWithCapitalLetters_ShouldGiveAHashedNameWithoutCapitalLetters()
    {
        string name = SemaphoreKeyEncoder.Encode("orders", new string('X', 300));

        name.ShouldContain("..");
        name.ShouldBe(name.ToLowerInvariant());
    }

    [Fact]
    public void Encode_SameKeyInTwoFactories_ShouldGiveDifferentNames()
    {
        SemaphoreKeyEncoder.Encode("orders", "1").ShouldNotBe(SemaphoreKeyEncoder.Encode("invoices", "1"));
    }

    [Fact]
    public void Encode_FactoryPrefixOfAnotherFactory_ShouldNotShareNames()
    {
        // The first period always ends the factory name, because a factory name has no period and a period of
        // a key is always escaped.
        string fromA = SemaphoreKeyEncoder.Encode("a", "b.2a");
        string fromAb = SemaphoreKeyEncoder.Encode("a-b", "2a");

        fromA.ShouldBe("a.b.2e2a");
        fromAb.ShouldBe("a-b.2a");
        fromA.ShouldNotBe(fromAb);
    }

    [Fact]
    public void Encode_SameKeyTwice_ShouldGiveTheSameName()
    {
        SemaphoreKeyEncoder.Encode("orders", "order:123").ShouldBe(SemaphoreKeyEncoder.Encode("orders", "order:123"));
    }

    [Fact]
    public void Encode_LongKey_ShouldBeHashedAndStayWithinTheLimit()
    {
        string key = new('x', 1000);

        string name = SemaphoreKeyEncoder.Encode("orders", key);

        name.Length.ShouldBeLessThanOrEqualTo(SemaphoreKeyEncoder.MaxSemaphoreNameLength);
        name.ShouldStartWith("orders.xxxx");
        name.ShouldContain("..");
        Should.NotThrow(() => ParameterValidation.ValidateSemaphoreName(name));
    }

    [Fact]
    public void Encode_LongKeysWithTheSameStart_ShouldGiveDifferentNames()
    {
        string common = new('x', 500);

        string first = SemaphoreKeyEncoder.Encode("orders", common + "1");
        string second = SemaphoreKeyEncoder.Encode("orders", common + "2");

        first.ShouldNotBe(second);
    }

    [Fact]
    public void Encode_LongKeyWithEscapes_ShouldNotEndTheReadablePartInsideAnEscape()
    {
        // Each ':' becomes ".3a". Whatever the cut, the readable part must not end in "." or ".3".
        for (int padding = 0; padding < 3; padding++)
        {
            string key = new string('x', padding) + string.Concat(Enumerable.Repeat(":", 200));

            string name = SemaphoreKeyEncoder.Encode("orders", key);
            string readable = name[..name.LastIndexOf("..", StringComparison.Ordinal)];

            readable.ShouldNotEndWith(".");
            readable[^3].ShouldBe('.', $"the readable part '{readable}' must end with a complete escape");
            Should.NotThrow(() => ParameterValidation.ValidateSemaphoreName(name));
        }
    }

    [Fact]
    public void Encode_HashedName_ShouldNotEqualAnyEscapedName()
    {
        // An escaped name can have ".." right after the factory name. A hashed name has it much later.
        string escaped = SemaphoreKeyEncoder.Encode("orders", "æ");
        string hashed = SemaphoreKeyEncoder.Encode("orders", new string('æ', 200));

        escaped.IndexOf("..", StringComparison.Ordinal).ShouldBe("orders".Length);
        hashed.LastIndexOf("..", StringComparison.Ordinal).ShouldBeGreaterThan(SemaphoreFactoryOptions.MaxNameLength + 1);
    }

    [Fact]
    public void Encode_KeyAtTheLimit_ShouldNotBeHashed()
    {
        string key = new('x', SemaphoreKeyEncoder.MaxSemaphoreNameLength - "orders.".Length);

        string name = SemaphoreKeyEncoder.Encode("orders", key);

        name.ShouldBe("orders." + key);
    }

    [Fact]
    public void Encode_KeyOneOverTheLimit_ShouldBeHashed()
    {
        string key = new('x', SemaphoreKeyEncoder.MaxSemaphoreNameLength - "orders.".Length + 1);

        string name = SemaphoreKeyEncoder.Encode("orders", key);

        name.ShouldContain("..");
        name.Length.ShouldBe(SemaphoreKeyEncoder.MaxSemaphoreNameLength);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Encode_MissingKey_ShouldThrow(string? key)
    {
        Should.Throw<ArgumentException>(() => SemaphoreKeyEncoder.Encode("orders", key!));
    }

    [Fact]
    public void Encode_KeyWithLoneSurrogate_ShouldThrow()
    {
        // A lenient encoder would turn each lone surrogate into U+FFFD, and two different keys would share a name.
        Should.Throw<ArgumentException>(() => SemaphoreKeyEncoder.Encode("orders", "a\uD800"));
    }

    [Theory]
    [InlineData("orders")]
    [InlineData("order-locks")]
    [InlineData("tenant_jobs")]
    [InlineData("a1")]
    [InlineData("console")]
    [InlineData("com10")]
    [InlineData("nul-jobs")]
    public void ValidateFactoryName_ValidName_ShouldNotThrow(string name)
    {
        Should.NotThrow(() => SemaphoreKeyEncoder.ValidateFactoryName(name));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("orders.v2")]
    [InlineData("order:locks")]
    [InlineData("order locks")]
    [InlineData("ordrer/æ")]
    [InlineData("Orders")]
    [InlineData("A1")]
    public void ValidateFactoryName_InvalidName_ShouldThrow(string? name)
    {
        Should.Throw<ArgumentException>(() => SemaphoreKeyEncoder.ValidateFactoryName(name!));
    }

    [Theory]
    [InlineData("con")]
    [InlineData("prn")]
    [InlineData("aux")]
    [InlineData("nul")]
    [InlineData("com0")]
    [InlineData("com1")]
    [InlineData("com9")]
    [InlineData("lpt0")]
    [InlineData("lpt1")]
    [InlineData("lpt9")]
    public void ValidateFactoryName_WindowsReservedName_ShouldThrow(string name)
    {
        // Windows refuses "con.123" as a directory name, so the File System provider could not use any key.
        ArgumentException exception = Should.Throw<ArgumentException>(() => SemaphoreKeyEncoder.ValidateFactoryName(name));

        exception.Message.ShouldContain("Windows");
    }

    [Fact]
    public void ValidateFactoryName_TooLong_ShouldThrow()
    {
        Should.Throw<ArgumentException>(() =>
            SemaphoreKeyEncoder.ValidateFactoryName(new string('a', SemaphoreFactoryOptions.MaxNameLength + 1)));
    }
}
