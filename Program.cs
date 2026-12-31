using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Quartz;
using Serilog;
using SignalRMVC;
using SignalRMVC.Areas.Identity.Data; // Make sure ApplicationUser is here
using SignalRMVC.CustomClasses;
using SignalRMVC.FreezeMonitor.Configuration;
using SignalRMVC.Models;

var builder = WebApplication.CreateBuilder(args);

// ✅ Use your actual connection string name here
var connectionString = builder.Configuration.GetConnectionString("AppDbContextConnection")
    ?? throw new InvalidOperationException("Connection string 'AppDbContextConnection' not found.");

//builder.Services.AddDbContext<AppDbContext>(options =>
//    options.UseSqlServer(connectionString));

builder.Services.AddDbContext<AppDbContext>((serviceProvider, options) =>
    options.UseSqlServer(connectionString, sql =>
    {
        sql.CommandTimeout(30); // 30 seconds
    })
    // feeds the Diagnostics page (slow/failed query tracking)
    .AddInterceptors(serviceProvider.GetRequiredService<SignalRMVC.FreezeMonitor.Services.DbDiagnosticsInterceptor>())
);


builder.Services.AddDefaultIdentity<ApplicationUser>(options =>
{
    options.SignIn.RequireConfirmedAccount = false;
})
.AddRoles<IdentityRole>()
.AddEntityFrameworkStores<AppDbContext>();

builder.Services.Configure<IdentityOptions>(options =>
{
    options.Password.RequireDigit = false;
    options.Password.RequiredLength = 8;
    options.Password.RequireNonAlphanumeric = false;
    options.Password.RequireUppercase = false;
    options.Password.RequireLowercase = false;
    options.Password.RequiredUniqueChars = 0;

    options.Lockout.AllowedForNewUsers = true;
    options.Lockout.MaxFailedAccessAttempts = 5;
    options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromDays(36500);
});

builder.Services.Configure<SecurityStampValidatorOptions>(options =>
{
    options.ValidationInterval = TimeSpan.FromMinutes(1);
});

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (context, token) =>
    {
        var reqPath = (context.HttpContext.Request.Path.Value ?? string.Empty).TrimEnd('/');
        var retrySeconds = string.Equals(reqPath, "/Home/GetMessagesByRoom", StringComparison.OrdinalIgnoreCase)
            ? "10"
            : "60";

        context.HttpContext.Response.Headers["Retry-After"] = retrySeconds;
        context.HttpContext.Response.ContentType = "text/plain; charset=utf-8";
        await context.HttpContext.Response.WriteAsync(
            $"Too many requests. Please wait {retrySeconds} seconds and try again.", token);
    };

    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(httpContext =>
    {
        var path = (httpContext.Request.Path.Value ?? string.Empty).TrimEnd('/');

        if (HttpMethods.IsPost(httpContext.Request.Method))
        {
            if (string.Equals(path, "/Identity/Account/Login", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(path, "/Identity/Account/ForgotPassword", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(path, "/Identity/Account/ResetPassword", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(path, "/Identity/Account/Register", StringComparison.OrdinalIgnoreCase))
            {
                var clientIp = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                var partitionKey = $"{clientIp}:{path.ToLowerInvariant()}";
                return RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey,
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 10,
                        Window = TimeSpan.FromMinutes(1),
                        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                        QueueLimit = 0,
                        AutoReplenishment = true
                    });
            }

            if (string.Equals(path, "/diagnostics/browser", StringComparison.OrdinalIgnoreCase))
            {
                var actor = httpContext.User?.FindFirstValue(ClaimTypes.NameIdentifier)
                    ?? httpContext.Connection.RemoteIpAddress?.ToString()
                    ?? "unknown";
                return RateLimitPartition.GetFixedWindowLimiter(
                    $"{actor}:diagnostics-browser",
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 10,
                        Window = TimeSpan.FromMinutes(1),
                        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                        QueueLimit = 0,
                        AutoReplenishment = true
                    });
            }
        }
        else if (HttpMethods.IsGet(httpContext.Request.Method) &&
                 string.Equals(path, "/Home/GetMessagesByRoom", StringComparison.OrdinalIgnoreCase))
        {
            var actor = httpContext.User?.FindFirstValue(ClaimTypes.NameIdentifier)
                ?? httpContext.Connection.RemoteIpAddress?.ToString()
                ?? "unknown";
            return RateLimitPartition.GetFixedWindowLimiter(
                $"{actor}:get-messages",
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 30,
                    Window = TimeSpan.FromSeconds(10),
                    QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                    QueueLimit = 0,
                    AutoReplenishment = true
                });
        }

        return RateLimitPartition.GetNoLimiter("none");
    });
});

builder.Services.AddAntiforgery(options =>
{
    options.HeaderName = "RequestVerificationToken";
});

builder.Services.AddControllersWithViews(options =>
{
    options.Filters.Add(new AutoValidateAntiforgeryTokenAttribute());
});
builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("ManagerOnly", policy => policy.RequireRole("Manager"));
});

builder.Services.AddRazorPages(options =>
{
    options.Conventions.AuthorizeAreaFolder("Identity", "/Account/Manage", "ManagerOnly");
}); // <--- This line fixes the error
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<UserInfoService>();

builder.Services.AddScoped<DatabaseJobService>();
builder.Services.AddFreezeMonitor(builder.Configuration);

// Validate QuartzSettings and build dynamic CRON expression
var dailyExecutionTime = builder.Configuration.GetValue<string>("QuartzSettings:DailyExecutionTime");
var (_, _, cronExpression) = QuartzCronHelper.ValidateAndBuildCron(dailyExecutionTime);
var pakistanTimeZone = TimeZoneInfo.FindSystemTimeZoneById("Pakistan Standard Time");

// Quartz.NET Configuration - Single daily job, lightweight single-thread pool
builder.Services.AddQuartz(q =>
{
    q.UseSimpleTypeLoader();
    q.UseInMemoryStore();
    q.UseDefaultThreadPool(tp =>
    {
        tp.MaxConcurrency = 1;
    });

    q.AddSchedulerListener<QuartzSchedulerListener>();

    var jobKey = new JobKey("DailyDatabaseJob", "DatabaseJobs");
    q.AddJob<DailyDatabaseJob>(opts => opts.WithIdentity(jobKey));

    q.AddTrigger(opts => opts
        .ForJob(jobKey)
        .WithIdentity("DailyDatabaseJob-trigger", "DatabaseJobs")
        .WithCronSchedule(cronExpression, x => x
            .InTimeZone(pakistanTimeZone)
            .WithMisfireHandlingInstructionDoNothing())
        .WithDescription("Executes daily stored procedure archive task"));
});

builder.Services.AddQuartzHostedService(q => q.WaitForJobsToComplete = true);

// Startup logging for Quartz initialization
Log.Information("----------------------------------");
Log.Information("Quartz Scheduler Initialized");
Log.Information("Execution Time:\n{DailyExecutionTime}", dailyExecutionTime);
Log.Information("Timezone:\nPakistan Standard Time");
Log.Information("Cron Expression:\n{CronExpression}", cronExpression);
Log.Information("----------------------------------");
Log.Information("Quartz Scheduler Initialized Successfully");

builder.Services.AddHttpClient(); // ✅ Register IHttpClientFactory
//builder.Services.AddHostedService<AppWatchdogService>();

//builder.Services.AddSignalR();
builder.Services.AddSignalR(options =>
{
    options.AddFilter<LoggingHubFilter>();
    options.KeepAliveInterval = TimeSpan.FromSeconds(15);
    options.ClientTimeoutInterval = TimeSpan.FromSeconds(60);
});


builder.Services.ConfigureApplicationCookie(options =>
{
    options.Cookie.IsEssential = true;
    options.ExpireTimeSpan = TimeSpan.FromHours(8);  // Full work shift
    options.SlidingExpiration = true;                  // Renew on activity
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.Cookie.SecurePolicy = builder.Environment.IsDevelopment()
        ? CookieSecurePolicy.SameAsRequest
        : CookieSecurePolicy.Always;
    options.LoginPath = "/Identity/Account/Login";
    options.Events.OnRedirectToLogin = context =>
    {
        // Return 401 for SignalR/API requests instead of redirecting to login page
        if (context.Request.Path.StartsWithSegments("/hubs") ||
            context.Request.Headers["Accept"].ToString().Contains("application/json"))
        {
            context.Response.StatusCode = 401;
        }
        else
        {
            context.Response.Redirect(context.RedirectUri);
        }
        return Task.CompletedTask;
    };
});


// Serilog setup moved to Host.UseSerilog
// Log.Logger setup removed

var dataProtectionBuilder = builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(@"D:\ChatAppKeys"))
    .SetApplicationName("arynewschat");

if (OperatingSystem.IsWindows())
{
    // Encrypts newly generated DataProtection keys at rest on Windows (works even when IIS Load User Profile = False)
    dataProtectionBuilder.ProtectKeysWithDpapi(protectToLocalMachine: true);
}


builder.Host.UseSerilog((context, services, configuration) => configuration
    .ReadFrom.Configuration(context.Configuration)
    .ReadFrom.Services(services)
    .Enrich.FromLogContext());

builder.Logging.ClearProviders();
builder.Logging.AddConsole();
builder.Logging.AddDebug();
builder.Logging.SetMinimumLevel(LogLevel.Information);

var app = builder.Build();


app.UseExceptionHandler(errorApp =>
{
    errorApp.Run(async context =>
    {
        context.Response.StatusCode = 500;
        context.Response.ContentType = "application/json";

        var exceptionHandlerPathFeature = context.Features.Get<IExceptionHandlerPathFeature>();
        var exception = exceptionHandlerPathFeature?.Error;

        var logger = context.RequestServices.GetRequiredService<ILogger<Program>>();

        if (exception is AntiforgeryValidationException antiEx)
        {
            logger.LogError(antiEx, "Antiforgery token validation failed on path: {Path}", context.Request.Path);
            context.Response.StatusCode = 400;
            await context.Response.WriteAsync("Invalid or expired CSRF token.");
            return;
        }

        logger.LogError(exception, "Unhandled exception occurred on path: {Path}", context.Request.Path);
        await context.Response.WriteAsync("An unexpected error occurred.");
    });
});

app.UseMiddleware<GlobalExceptionMiddleware>(); // 👈 Add this first
if (!app.Environment.IsDevelopment())
{
    app.UseHsts();
}
app.UseHttpsRedirection();
app.Use(async (context, next) =>
{
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["X-Frame-Options"] = "SAMEORIGIN";
    context.Response.Headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
    context.Response.Headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
    await next();
});
app.UseStaticFiles();
app.UseSerilogRequestLogging(options =>
{
    // Log only slow or failed requests; routine 2xx requests are not worth the disk I/O
    options.GetLevel = (httpContext, elapsedMs, ex) =>
        // WebSocket / streaming hub connections last as long as the chat page is open; their duration is not a problem
        ex == null && httpContext.Request.Path.StartsWithSegments("/hubs") && !httpContext.Request.Path.Value!.EndsWith("/negotiate", StringComparison.OrdinalIgnoreCase)
            ? Serilog.Events.LogEventLevel.Debug
        : ex != null || httpContext.Response.StatusCode >= 500 ? Serilog.Events.LogEventLevel.Error
        : httpContext.Response.StatusCode >= 400 || elapsedMs > 2000 ? Serilog.Events.LogEventLevel.Warning
        : Serilog.Events.LogEventLevel.Debug;
});
//app.UseMiddleware<ResponseTimeMiddleware>();

app.UseRouting();

app.UseAuthentication(); // ✅ Important for Identity
app.UseRateLimiter();
// After authentication so long-running requests show the real user name (not "anonymous")
app.UseFreezeMonitorRequestMonitoring();
app.UseAuthorization();

// Routing
app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}");

app.MapRazorPages(); // ✅ For Identity UI pages
app.MapHub<BasicChatHub>("/hubs/basicchat"); // ✅ SignalR Hub route

app.Run();
