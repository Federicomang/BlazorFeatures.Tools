using BlazorFeatures.Abstractions.Enums;
using BlazorFeatures.Base.Attributes;
using System.Runtime.CompilerServices;

[assembly: FeatureAssembly(RenderType.Client)]
[assembly: InternalsVisibleTo("BlazorFeatures.Tools.Tests")]
[assembly: InternalsVisibleTo("BlazorFeatures.Tools.Client.Web")]
