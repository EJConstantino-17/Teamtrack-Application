using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.UI.Services;
using Microsoft.EntityFrameworkCore;
using TeamTrack.Data;
using TeamTrack.Models;
using TeamTrack.Services;
using Microsoft.AspNetCore.Mvc;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection") ?? throw new InvalidOperationException("Connection string 'DefaultConnection' not found.");
builder.Services.AddDbContext<ApplicationDbContext>(options =>
    options.UseSqlServer(connectionString));
builder.Services.AddDatabaseDeveloperPageExceptionFilter();

builder.Services.AddDefaultIdentity<ApplicationUser>(options =>
{
    options.Password.RequiredLength = 8;
    options.User.RequireUniqueEmail = true;
    options.SignIn.RequireConfirmedEmail = true;
})
    .AddRoles<IdentityRole>()
    .AddEntityFrameworkStores<ApplicationDbContext>();
builder.Services.ConfigureApplicationCookie(options =>
{
    options.ExpireTimeSpan = TimeSpan.FromMinutes(30);
    options.SlidingExpiration = true;
});
// Revalidate existing cookies on each new request so other browser sessions cannot
// keep using an Identity account after it has been deleted.
builder.Services.Configure<SecurityStampValidatorOptions>(options =>
    options.ValidationInterval = TimeSpan.Zero);
builder.Services.Configure<IdentityEmailOptions>(builder.Configuration.GetSection("IdentityEmail"));
builder.Services.AddTransient<IEmailSender, IdentityEmailSender>();
builder.Services.AddScoped<IAccountDeletionService, AccountDeletionService>();
builder.Services.AddScoped<ProjectWorkspaceService>();
builder.Services.AddScoped<GroupWorkspaceService>();
builder.Services.AddScoped<ProjectTaskService>();
builder.Services.AddScoped<ContributionService>();
builder.Services.AddScoped<PeerEvaluationService>();
builder.Services.AddControllersWithViews(options =>
{
    options.Filters.Add(
        new AutoValidateAntiforgeryTokenAttribute());
});

// Configure anti-forgery tokens for JavaScript requests.
builder.Services.AddAntiforgery(options =>
{
    options.HeaderName = "RequestVerificationToken";
});

var app = builder.Build();

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.UseMigrationsEndPoint();
}
else
{
    app.UseExceptionHandler("/Home/Error");
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}

app.UseHttpsRedirection();
app.UseRouting();

app.UseAuthentication();
app.UseAuthorization();

// Disable access to two-factor authentication management.
var disabledAccountPages = new HashSet<string>(
    StringComparer.OrdinalIgnoreCase)
{
    "/Identity/Account/Manage/TwoFactorAuthentication",
    "/Identity/Account/Manage/EnableAuthenticator",
    "/Identity/Account/Manage/Disable2fa",
    "/Identity/Account/Manage/ResetAuthenticator",
    "/Identity/Account/Manage/GenerateRecoveryCodes",
    "/Identity/Account/Manage/ShowRecoveryCodes"
};

app.Use(async (context, next) =>
{
    var page = context.Request.RouteValues["page"]?.ToString();
    var area = context.Request.RouteValues["area"]?.ToString();

    if (disabledAccountPages.Contains(
        context.Request.Path.Value?.TrimEnd('/') ?? "") ||
        disabledAccountPages.Contains($"/{area}{page}"))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }

    await next();
});

app.MapStaticAssets();

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}")
    .WithStaticAssets();

app.MapRazorPages()
   .WithStaticAssets();

app.Run();
