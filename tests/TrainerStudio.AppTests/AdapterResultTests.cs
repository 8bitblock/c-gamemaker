using System.IO;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;
public sealed class AdapterResultTests
{
    private static AdapterDefinition Adapter()=>new(){Commands=[new(){Id="inspect",Results=[new(){Key="value",Label="Value",Kind=AdapterArgumentKind.Integer,NumericType=ValueKind.UInt64}]}]};
    [Fact] public void ResultKeepsUnsigned64Precision()
    {
        var adapter=Adapter();var result=new AdapterCallResult(true,"",new Dictionary<string,string>{{"value",ulong.MaxValue.ToString(System.Globalization.CultureInfo.InvariantCulture)}});
        AdapterValidation.ValidateResult(adapter,"inspect",result);Assert.Equal("18446744073709551615",result.Values["value"]);
    }
    [Theory][InlineData("9223372036854775808.5")][InlineData("18446744073709551616")][InlineData("NaN")]
    public void InvalidIntegerResultIsRejected(string value)=>Assert.Throws<InvalidDataException>(()=>AdapterValidation.ValidateResult(Adapter(),"inspect",new(true,"",new Dictionary<string,string>{{"value",value}})));
    [Fact] public void MissingResultIsRejected()=>Assert.Throws<InvalidDataException>(()=>AdapterValidation.ValidateResult(Adapter(),"inspect",new(true,"",new Dictionary<string,string>())));
    [Fact] public void FailedActionDoesNotNeedSuccessResultFields()=>AdapterValidation.ValidateResult(Adapter(),"inspect",new(false,"Not ready",new Dictionary<string,string>()));
    [Fact] public void ScientificNumberBoundsAndMissingDefaultsAreValidated()
    {
        var adapter=Adapter();adapter.Commands[0].Results[0]=new(){Key="value",Label="Value",Kind=AdapterArgumentKind.Number,NumericType=ValueKind.Float64,Minimum="1e100",Maximum="1e200"};
        AdapterValidation.Validate(adapter);AdapterValidation.ValidateResult(adapter,"inspect",new(true,"",new Dictionary<string,string>{{"value","1e150"}}));
        adapter.Commands[0].Results[0].Maximum="NaN";Assert.Throws<ArgumentException>(()=>AdapterValidation.Validate(adapter));
    }
}
