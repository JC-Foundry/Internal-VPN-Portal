using Hangfire;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using VPN_Portal.Areas.Admin.Services;
using VPN_Portal.Areas.Security.Services;
using VPN_Portal.Authentication;
using VPN_Portal.Authentication.UserClaims;
using VPN_Portal.Data;
using VPN_Portal.Hangfire;
using VPN_Portal.Middleware;
using VPN_Portal.Services;
using VPN_Portal.Services.Config;
using VPN_Portal.Services.DNS;

var builder = WebApplication.CreateBuilder(args);

// Docker secrets
if (Directory.Exists("/run/secrets"))
    builder.Configuration.AddKeyPerFile("/run/secrets", optional: false);

// Persistent Data Protection keys
var dataProtectionPath =
    builder.Configuration["DataProtection:KeyPath"];

if (!string.IsNullOrWhiteSpace(dataProtectionPath))
{
    builder.Services
        .AddDataProtection()
        .PersistKeysToFileSystem(
            new DirectoryInfo(dataProtectionPath))
        .SetApplicationName("VPN-Portal");
}

// Add services to the container.
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection") ??
                       throw new InvalidOperationException("Connection string 'DefaultConnection' not found.");
builder.Services.AddDbContext<ApplicationDbContext>(options =>
    options.UseSqlServer(connectionString));
var hangfireConnection = builder.Configuration.GetConnectionString("HangfireConnection") ??
                         throw new InvalidOperationException("Connection string 'HangfireConnection' not found.");
builder.Services.AddHangfire(config => config.UseSqlServerStorage(hangfireConnection));

builder.Services.AddDefaultIdentity<ApplicationUser>(options =>
    {
        options.SignIn.RequireConfirmedAccount = false;
        options.Password.RequireDigit = true;
        options.Password.RequireUppercase = true;
        options.Password.RequireLowercase = true;
        options.Password.RequiredLength = 8;
        options.User.RequireUniqueEmail = true;
        options.Lockout.MaxFailedAccessAttempts = 5;
    })
    .AddRoles<IdentityRole>()
    .AddEntityFrameworkStores<ApplicationDbContext>();

builder.Services.AddScoped<UserInfo>(sp => new UserInfo());
builder.Services.AddScoped<IUserClaimsPrincipalFactory<ApplicationUser>, UserClaimsPrincipalFactory>();

builder.Services.AddDatabaseDeveloperPageExceptionFilter();

//Services:
builder.Services.AddScoped<DeviceService>();
builder.Services.AddScoped<AdminService>();
builder.Services.AddScoped<VpnManagementService>();
builder.Services.AddScoped<DnsManagementService>();
builder.Services.AddScoped<ReservationService>();
builder.Services.AddScoped<VpnService>();
builder.Services.AddScoped<VpnConfigService>();
builder.Services.AddScoped<PeerService>();
builder.Services.AddScoped<DownloadTokenService>();
builder.Services.AddTransient<KeyGenerationService>();
builder.Services.AddScoped<SecurityService>();
builder.Services.AddScoped<SecurityActionService>();
builder.Services.AddSingleton<SecurityCache>(sp =>
{
    var cache = new SecurityCache(sp, sp.GetRequiredService<IConfiguration>());
    cache.BuildCache().Wait();
    return cache;
});

//Hangfire jobs:
builder.Services.AddScoped<RecurringJobs>();
builder.Services.AddScoped<UpdateJobs>();
builder.Services.AddScoped<MaintenanceJobs>();
builder.Services.AddScoped<SecurityJobs>();

builder.Services.AddHangfireServer();
builder.Services.AddRazorPages();

// Add Syncfusion services
var syncfusionLicenseKey = builder.Configuration.GetSection("SYNCFUSION-KEY").Value;
Syncfusion.Licensing.SyncfusionLicenseProvider.RegisterLicense(syncfusionLicenseKey);

var app = builder.Build();

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.UseMigrationsEndPoint();
}
else
{
    app.UseExceptionHandler("/Error");
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}

app.UseHttpsRedirection();

app.UseRouting();

app.UseStaticFiles();

app.UseAuthentication();
app.UseUserInfo();
app.UseAccountDisabled();
app.UseAuthorization();

app.UseHangfireDashboard(options: new DashboardOptions{Authorization = [new HangfireAuthorisationFilter(SystemRoles.SystemAdmin)]});

app.MapStaticAssets();
app.MapRazorPages()
    .WithStaticAssets();

await HostDefaults();
app.Run();


async Task HostDefaults()
{
    using var scope = app.Services.CreateScope();
    var sp = scope.ServiceProvider;
    var context = sp.GetRequiredService<ApplicationDbContext>();
    var jobs = sp.GetRequiredService<RecurringJobs>();
    
    jobs.RegisterJobs();
    
    var userManager = sp.GetRequiredService<UserManager<ApplicationUser>>();
    var roleManager = sp.GetRequiredService<RoleManager<IdentityRole>>();
    
    await context.Database.MigrateAsync();
    
    async Task ConfirmRoleSetup(string role)
    {
        if (!await roleManager.RoleExistsAsync(role))
        {
            await roleManager.CreateAsync(new IdentityRole(role));
        }
    }

    await ConfirmRoleSetup(SystemRoles.SystemAdmin);
    await ConfirmRoleSetup(SystemRoles.StandardUser);
    await ConfirmRoleSetup(SystemRoles.ReadOnlyUser);
    
    var adminUser = await userManager.FindByNameAsync("portaladmin");
    if (adminUser == null)
    {
        var email = builder.Configuration.GetSection("Admin:Email").Value;
        var username = builder.Configuration.GetSection("Admin:Username").Value;
        var password = builder.Configuration.GetSection("Admin:Password").Value;

        if (!string.IsNullOrEmpty(email)
            && !string.IsNullOrEmpty(username)
            && !string.IsNullOrEmpty(password))
        {
            adminUser = new ApplicationUser
            {
                Email = email,
                UserName = username,
                DisplayName = "Portal Admin",
                LastLogin = DateTime.Now,
                EmailConfirmed = true,
                TwoFactorEnabled = false
            };
            await userManager.CreateAsync(adminUser);
            await userManager.AddToRoleAsync(adminUser, SystemRoles.SystemAdmin);
            var p = password;
            await userManager.AddPasswordAsync(adminUser, p);
        }
    }
    else if (!await userManager.IsInRoleAsync(adminUser, SystemRoles.SystemAdmin))
    {
        await userManager.AddToRoleAsync(adminUser, SystemRoles.SystemAdmin);
    }
    
    //Load valid-users (assume DB is clean)
    var securityCache = sp.GetRequiredService<SecurityCache>();
    var userIds = await context.Users.Select(u => (ApplicationUser)u)
        .Select(u => u.Id).ToListAsync();
    await securityCache.UpdateValidUsersFile(userIds);
}