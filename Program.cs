using EnglishLeadBot;
using Microsoft.EntityFrameworkCore;

var builder = Host.CreateApplicationBuilder(args);
builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: false);
builder.Configuration.AddEnvironmentVariables();
builder.Services.Configure<TelegramOptions>(builder.Configuration);
builder.Services.Configure<GroqOptions>(builder.Configuration.GetSection("Groq"));
builder.Services.AddHttpClient<ILeadAnalyzer, GroqLeadAnalyzer>(client =>
{
    client.BaseAddress = new Uri("https://api.groq.com/openai/v1/");
    client.Timeout = TimeSpan.FromSeconds(20);
});
builder.Services.AddDbContextFactory<LeadDbContext>(options =>
    options.UseSqlite(builder.Configuration.GetConnectionString("DefaultConnection") ?? "Data Source=english-lead-bot.db"));
builder.Services.AddHostedService<Worker>();

var host = builder.Build();
host.Run();
