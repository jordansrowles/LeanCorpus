using OrchardCore.ResourceManagement.TagHelpers;

var builder = WebApplication.CreateBuilder(args);

// Compose the CMS explicitly. The all-in-one CMS targets bring in Lucene.
builder.Services.AddOrchardCore()
    .AddCommands().AddSecurity().AddMvc().AddIdGeneration()
    .AddEmailAddressValidator().AddPhoneFormatValidator().AddHtmlSanitizer()
    .AddSetupFeatures("OrchardCore.Setup", "OrchardCore.AutoSetup")
    .AddDataAccess().AddDataStorage().AddBackgroundService().AddScripting()
    .AddTheming().AddGlobalFeatures("OrchardCore.Liquid.Core").AddCaching()
    .ConfigureServices(services =>
    {
        services.AddResourceManagement();
        services.AddTagHelpers<LinkTagHelper>();
        services.AddTagHelpers<MetaTagHelper>();
        services.AddTagHelpers<ResourcesTagHelper>();
        services.AddTagHelpers<ScriptTagHelper>();
        services.AddTagHelpers<StyleTagHelper>();
    });

var app = builder.Build();
app.UseOrchardCore();
await app.RunAsync();
