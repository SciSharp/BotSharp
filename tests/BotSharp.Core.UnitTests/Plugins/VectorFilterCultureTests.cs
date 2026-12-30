using System.Globalization;
using System.Reflection;
using BotSharp.Abstraction.Options;
using BotSharp.Abstraction.VectorStorage.Enums;
using BotSharp.Abstraction.VectorStorage.Models;
using BotSharp.Plugin.Chroma;
using BotSharp.Plugin.Qdrant;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Qdrant.Client.Grpc;
using Xunit;

namespace BotSharp.Core.UnitTests.Plugins;

/// <summary>
/// Range filter values arrive as JSON text ("0.5") from the filter API,
/// so they are read with the invariant culture. Reading them with the host culture turned "0.5" into 5
/// on de-DE hosts and dropped the condition on ar-IQ hosts, which then matched every point.
/// </summary>
public class VectorFilterCultureTests
{
    private static FieldCondition? BuildRange(VectorFilterRange range)
    {
        var db = new QdrantDb(new QdrantSetting(), new BotSharpOptions(), NullLogger<QdrantDb>.Instance, Mock.Of<IServiceProvider>());
        var method = typeof(QdrantDb).GetMethod("BuildRangeFieldCondition", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return (FieldCondition?)method.Invoke(db, [range]);
    }

    private static T WithCulture<T>(string name, Func<T> action)
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo(name);
            return action();
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [Theory]
    [InlineData("de-DE")]
    [InlineData("ar-IQ")]
    [InlineData("fa-IR")]
    [InlineData("tr-TR")]
    public void Double_range_value_is_read_with_the_invariant_culture(string culture)
    {
        var range = new VectorFilterRange
        {
            Key = "score",
            DataType = VectorPayloadDataType.Double,
            Conditions = [new VectorFilterRangeCondition { Operator = "gte", Value = "0.5" }]
        };

        var condition = WithCulture(culture, () => BuildRange(range));

        Assert.NotNull(condition);
        Assert.Equal(0.5, condition!.Range.Gte);
    }

    [Theory]
    [InlineData("de-DE")]
    [InlineData("ar-IQ")]
    public void Chroma_double_range_value_is_read_with_the_invariant_culture(string culture)
    {
        var range = new VectorFilterRange
        {
            Key = "score",
            DataType = VectorPayloadDataType.Double,
            Conditions = [new VectorFilterRangeCondition { Operator = "gte", Value = "0.5" }]
        };
        var db = new ChromaDb(new ChromaSetting(), NullLogger<ChromaDb>.Instance, Mock.Of<IServiceProvider>());
        var method = typeof(ChromaDb).GetMethod("BuildRangeCondition", BindingFlags.Instance | BindingFlags.NonPublic)!;

        var condition = WithCulture(culture, () => method.Invoke(db, [range]));

        Assert.NotNull(condition);
        var where = condition!.GetType().GetProperty("Where")!.GetValue(condition)!;
        Assert.Equal("{\"score\":{\"$gte\":0.5}}", where.ToString());
    }
}
