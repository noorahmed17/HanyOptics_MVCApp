using System.Text;
using HanyOptics.BusinessLogic;
using HanyOptics.BusinessLogic.Auth;
using HanyOptics.BusinessLogic.Interfaces;
using HanyOptics.DataAccess;
using HanyOptics.Web;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.IdentityModel.Tokens;

var builder = WebApplication.CreateBuilder(args);

// --- Services ---------------------------------------------------------

builder.Services.AddControllersWithViews();

// The shop runs on whatever connection it has, and these pages are mostly Arabic markup -
// which compresses very well. Enabled for HTTPS too: the BREACH concern that used to rule
// that out needs an attacker able to inject into a response that also echoes a secret, and
// the only secret here is an HttpOnly cookie the body never reflects.
builder.Services.AddResponseCompression(options =>
{
    options.EnableForHttps = true;
    options.MimeTypes = ResponseCompressionDefaults.MimeTypes.Concat(
    [
        "application/json",
        "image/svg+xml"
    ]);
});

// Infrastructure: EF Core contexts, repositories, Identity store (AspNetUsers/AspNetRoles).
builder.Services.AddHanyOpticsDataAccess(builder.Configuration);
builder.Services.AddHanyOpticsIdentity(builder.Configuration);

// Business rules: order/customer services, JWT issuance, auth orchestration, seeding.
builder.Services.AddHanyOpticsBusinessLogic(builder.Configuration);

// Supplies the acting user's business `users`.user_id to the services, so every stored
// procedure stamps whoever actually performed the operation.
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ICurrentUser, CurrentUser>();

// The JWT lives in a cookie encrypted with the data-protection keys. Those keys are held
// in memory by default, so every restart mints new ones, every existing cookie becomes
// undecryptable, and every signed-in user is silently logged out. That is tolerable on a
// dev machine and not tolerable on a host that recycles the process, so the keys are
// written to disk and outlive the process.
//
// The path sits under the content root because that is the one directory a hosted site can
// reliably write to; on Windows hosting it maps inside the site's own folder.
builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(builder.Environment.ContentRootPath, "App_Data", "keys")))
    .SetApplicationName("HanyOptics");

// The "new order" wizard builds the order in the session and only writes it to the
// database on the final step, so an abandoned wizard leaves nothing behind.
builder.Services.AddDistributedMemoryCache();
builder.Services.AddSession(options =>
{
    options.IdleTimeout = TimeSpan.FromHours(2);
    options.Cookie.HttpOnly = true;
    options.Cookie.IsEssential = true;
});
builder.Services.AddScoped<IOrderDraftStore, SessionOrderDraftStore>();

// The order-detail popup's "hold several changes, apply them all on the outer تأكيد"
// staging area - same session mechanism as the new-order wizard's draft.
builder.Services.AddScoped<IPendingOrderEditsStore, SessionPendingOrderEditsStore>();

var jwtOptions = builder.Configuration.GetSection(JwtOptions.SectionName).Get<JwtOptions>()
    ?? throw new InvalidOperationException("Jwt configuration section is missing.");

// This is an MVC app: the JWT travels in an HttpOnly cookie instead of an Authorization
// header, and a 401/403 challenge redirects to the login/access-denied page rather than
// returning a bare status code. This wiring is host/middleware-level, so it lives here.
builder.Services.AddAuthentication(options =>
    {
        options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
        options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
        options.DefaultScheme = JwtBearerDefaults.AuthenticationScheme;
    })
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = jwtOptions.Issuer,
            ValidateAudience = true,
            ValidAudience = jwtOptions.Audience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtOptions.Key)),
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromMinutes(1)
        };

        options.Events = new JwtBearerEvents
        {
            OnMessageReceived = context =>
            {
                if (context.Request.Cookies.TryGetValue(AuthCookie.Name, out var token))
                    context.Token = token;
                return Task.CompletedTask;
            },
            OnForbidden = context =>
            {
                context.Response.Redirect("/Account/AccessDenied");
                return Task.CompletedTask;
            },
            OnChallenge = context =>
            {
                context.HandleResponse();
                var returnUrl = Uri.EscapeDataString(context.Request.Path + context.Request.QueryString);
                context.Response.Redirect($"/Account/Login?returnUrl={returnUrl}");
                return Task.CompletedTask;
            }
        };
    });

var app = builder.Build();

// --- Middleware pipeline -----------------------------------------------

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
    app.UseHsts();
}

app.UseHttpsRedirection();
app.UseResponseCompression();

// The stylesheet and scripts are referenced with asp-append-version, so their URLs change
// whenever their contents do. That makes a long cache safe: the browser can hold them for a
// year and still pick up an edit immediately, because the edit produces a different URL.
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx =>
    {
        var query = ctx.Context.Request.Query;
        if (query.ContainsKey("v"))
            ctx.Context.Response.Headers.CacheControl = "public,max-age=31536000,immutable";

        // The fonts are referenced from site.css without ?v=, but the files never change, so
        // they can be held for a year too. If a font is ever replaced, give the new file a new
        // name (and point site.css at it): browsers will keep the old file for a year.
        else if (ctx.Context.Request.Path.StartsWithSegments("/fonts"))
            ctx.Context.Response.Headers.CacheControl = "public,max-age=31536000,immutable";
    }
});

app.UseRouting();

app.UseSession();

app.UseAuthentication();
app.UseAuthorization();

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}");

using (var scope = app.Services.CreateScope())
{
    var seeder = scope.ServiceProvider.GetRequiredService<IIdentitySeeder>();
    await seeder.SeedAsync();
}

app.Run();

// Top-level statements compile into an internal Program class, which a test host cannot
// reach. Declaring it here makes WebApplicationFactory<Program> possible - the app can be
// booted in-process and driven through its real middleware, controllers and views without
// a browser or a login. Nothing at runtime is affected.
public partial class Program;
