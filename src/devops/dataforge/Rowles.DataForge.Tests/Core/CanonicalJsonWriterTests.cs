using System.Globalization;
using System.Text;
using Rowles.DataForge;

namespace Rowles.DataForge.Tests.Core;

public sealed class CanonicalJsonWriterTests
{
    [Fact]
    public void Strings_escape_quotes_backslashes_and_controls_in_lowercase_hex()
    {
        var bytes = Write(writer =>
        {
            writer.WriteStartObject();
            writer.WritePropertyName("value");
            writer.WriteStringValue("\"\\\0\u001f");
            writer.WriteEndObject();
            writer.WriteLine();
        });

        Assert.Equal(Encoding.UTF8.GetBytes("""{"value":"\"\\\u0000\u001f"}""" + "\n"), bytes);
    }

    [Fact]
    public void Valid_non_ascii_scalars_are_written_as_raw_utf8()
    {
        const string value = "café 東京 مرحبا";
        var bytes = Write(writer =>
        {
            writer.WriteStartObject();
            writer.WritePropertyName("text");
            writer.WriteStringValue(value);
            writer.WriteEndObject();
            writer.WriteLine();
        });

        var text = Encoding.UTF8.GetString(bytes);
        Assert.Equal("{\"text\":\"café 東京 مرحبا\"}\n", text);
        Assert.DoesNotContain("\\u", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0xD800)]
    [InlineData(0xDC00)]
    public void Unpaired_surrogate_is_rejected(int codeUnit)
    {
        // Construct at runtime: this toolchain replaces lone surrogate literals with U+FFFD.
        var malformed = new string((char)codeUnit, 1);
        Assert.Equal(1, malformed.Length);
        Assert.Equal(codeUnit, (int)malformed[0]);
        using var stream = new MemoryStream();
        using var writer = new CanonicalJsonWriter(stream);
        writer.WriteStartObject();
        writer.WritePropertyName("bad");
        Assert.Throws<ArgumentException>(() => writer.WriteStringValue(malformed));
    }

    [Fact]
    public void Valid_surrogate_pair_is_written_as_utf8()
    {
        var value = new string([(char)0xD83D, (char)0xDE00]);
        var bytes = Write(writer => writer.WriteStringValue(value));
        Assert.Equal(new byte[] { 0x22, 0xF0, 0x9F, 0x98, 0x80, 0x22 }, bytes);
    }

    [Fact]
    public void Integer_boundaries_use_invariant_decimal_text()
    {
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            var bytes = Write(writer =>
            {
                writer.WriteStartArray();
                writer.WriteInt32Value(int.MinValue);
                writer.WriteInt32Value(int.MaxValue);
                writer.WriteInt64Value(long.MinValue);
                writer.WriteInt64Value(long.MaxValue);
                writer.WriteUInt64Value(ulong.MaxValue);
                writer.WriteEndArray();
                writer.WriteLine();
            });
            Assert.Equal("[-2147483648,2147483647,-9223372036854775808,9223372036854775807,18446744073709551615]\n", Encoding.UTF8.GetString(bytes));
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    [Fact]
    public void Property_order_empty_strings_and_final_lf_are_preserved()
    {
        var bytes = Write(writer =>
        {
            writer.WriteStartObject();
            writer.WritePropertyName("ordinal");
            writer.WriteInt64Value(0);
            writer.WritePropertyName("body");
            writer.WriteStringValue(string.Empty);
            writer.WriteEndObject();
            writer.WriteLine();
        });

        Assert.Equal("{\"ordinal\":0,\"body\":\"\"}\n", Encoding.UTF8.GetString(bytes));
        Assert.Equal((byte)'\n', bytes[^1]);
    }

    [Fact]
    public void Vector_float_bits_use_little_endian_words_then_base64()
    {
        var bytes = Write(writer =>
        {
            writer.WriteStartArray();
            writer.WriteSingleBitsBase64Value([1.0f, -2.5f]);
            writer.WriteEndArray();
            writer.WriteLine();
        });

        Assert.Equal("[\"AACAPwAAIMA=\"]\n", Encoding.UTF8.GetString(bytes));
    }

    [Fact]
    public void Timestamps_use_utc_and_seven_fractional_digits()
    {
        var value = new DateTimeOffset(2024, 2, 3, 4, 5, 6, TimeSpan.FromHours(2)).AddTicks(1_234_567);
        var bytes = Write(writer =>
        {
            writer.WriteStartArray();
            writer.WriteUtcTimestampValue(value);
            writer.WriteEndArray();
            writer.WriteLine();
        });

        Assert.Equal("[\"2024-02-03T02:05:06.1234567Z\"]\n", Encoding.UTF8.GetString(bytes));
    }

    [Fact]
    public void Every_control_character_is_escaped_and_nothing_else_is()
    {
        for (int value = 0; value < 0x3000; value++)
        {
            string expected = value switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                < 0x20 => $"\\u{value:x4}",
                _ => ((char)value).ToString()
            };
            Assert.Equal($"\"{expected}\"\n", Encoding.UTF8.GetString(Write(writer =>
            {
                writer.WriteStringValue(((char)value).ToString());
                writer.WriteLine();
            })));
        }
    }

    [Fact]
    public void Property_order_is_kept_in_nested_objects_and_arrays()
    {
        var bytes = Write(writer =>
        {
            writer.WriteStartObject();
            foreach (string name in new[] { "z", "a", "m" })
            {
                writer.WritePropertyName(name);
                writer.WriteStartArray();
                writer.WriteStartObject();
                writer.WritePropertyName("2");
                writer.WriteBooleanValue(true);
                writer.WritePropertyName("1");
                writer.WriteNullValue();
                writer.WriteEndObject();
                writer.WriteInt32Value(7);
                writer.WriteEndArray();
            }
            writer.WriteEndObject();
            writer.WriteLine();
        });
        Assert.Equal("""{"z":[{"2":true,"1":null},7],"a":[{"2":true,"1":null},7],"m":[{"2":true,"1":null},7]}""" + "\n", Encoding.UTF8.GetString(bytes));
    }

    [Theory]
    [InlineData(0x00000000u, "AAAAAA==")]
    [InlineData(0x80000000u, "AAAAgA==")]
    [InlineData(0x7FC12345u, "RSPBfw==")]
    [InlineData(0xFF800000u, "AACA/w==")]
    [InlineData(0x01020304u, "BAMCAQ==")]
    public void Every_float_bit_is_kept(uint bits, string expected)
        => Assert.Equal($"\"{expected}\"\n", Encoding.UTF8.GetString(Write(writer =>
        {
            writer.WriteSingleBitsBase64Value([BitConverter.UInt32BitsToSingle(bits)]);
            writer.WriteLine();
        })));

    [Theory]
    [InlineData("2024-01-01T00:00:00.0000000+00:00", "2024-01-01T00:00:00.0000000Z")]
    [InlineData("2023-12-31T20:30:00.1000000-05:30", "2024-01-01T02:00:00.1000000Z")]
    [InlineData("0001-01-01T00:00:00.0000001+00:00", "0001-01-01T00:00:00.0000001Z")]
    [InlineData("9999-12-31T23:59:59.9999999+00:00", "9999-12-31T23:59:59.9999999Z")]
    public void Timestamps_keep_every_digit_whatever_the_offset(string value, string expected)
        => Assert.Equal($"\"{expected}\"\n", Encoding.UTF8.GetString(Write(writer =>
        {
            writer.WriteUtcTimestampValue(DateTimeOffset.Parse(value, System.Globalization.CultureInfo.InvariantCulture));
            writer.WriteLine();
        })));

    private static byte[] Write(Action<CanonicalJsonWriter> action)
    {
        using var stream = new MemoryStream();
        using (var writer = new CanonicalJsonWriter(stream))
            action(writer);
        return stream.ToArray();
    }
}
