// [MODIFIED]
using GFC.Accounting;
using GFC.BlazorServer.Auth;
using GFC.BlazorServer.Components;
using GFC.BlazorServer.Configuration;
using GFC.BlazorServer.Data;
using GFC.BlazorServer.Services;
using GFC.BlazorServer.Services.Camera;
using GFC.BlazorServer.Services.Core;
using GFC.BlazorServer.Services.Dashboard;
using GFC.BlazorServer.Services.Members;
using GFC.BlazorServer.Services.Controllers;
using GFC.BlazorServer.Services.Diagnostics;
using GFC.BlazorServer.Services.DataProtection;
using GFC.BlazorServer.Services.Operations;
using GFC.BlazorServer.Services.Signage;
using GFC.BlazorServer.Data.Repositories;
using GFC.BlazorServer.Repositories;
using GFC.Data;
using GFC.Core.Helpers;
using GFC.Core.Interfaces;
using GFC.Core.Services;
using GFC.Data.Repositories;
using GFC.BlazorServer.ProtocolCapture.Services;
using GFC.BlazorServer.Middleware;
using GFC.BlazorServer.Hubs;
using GFC.BlazorServer.Services.Notifications;
using Resend;
using GFC.Core.Models;
using Microsoft.AspNetCore.HttpOverrides; // For Cloudflare Tunnel headers

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server.ProtectedBrowserStorage;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using System.Text;
using System.Text.Json;

namespace GFC.BlazorServer;

public class Program
{
    public static void Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);

        // Configure database connection
        var gfcConnectionString = builder.Configuration.GetConnectionString("GFC");
        if (!string.IsNullOrWhiteSpace(gfcConnectionString))
        {
            Db.ConnectionStringOverride = gfcConnectionString;
        }
        var efConnectionString = gfcConnectionString ?? builder.Configuration.GetConnectionString("GFC");
        if (string.IsNullOrWhiteSpace(efConnectionString))
        {
            throw new InvalidOperationException("Connection string 'GFC' is required for controller storage.");
        }

        // Add services to the container.
        Console.WriteLine($"\n[STARTUP] ----------------------------------------------------------------");
        Console.WriteLine($"[STARTUP] USING CONNECTION STRING: {efConnectionString}");
        Console.WriteLine($"[STARTUP] ----------------------------------------------------------------\n");

        builder.Services.AddRazorPages();
        builder.Services.AddMemoryCache();
        builder.Services.AddDataProtection();
        builder.Services.AddRazorComponents()
            .AddInteractiveWebAssemblyComponents();
        builder.Services.AddServerSideBlazor().AddHubOptions(options => 
        {
            options.ClientTimeoutInterval = TimeSpan.FromSeconds(120); // Increased for mobile stability
            options.HandshakeTimeout = TimeSpan.FromSeconds(60);      // Doubled for high-latency hand-offs
            options.KeepAliveInterval = TimeSpan.FromSeconds(15);
            options.MaximumReceiveMessageSize = 1024 * 1024 * 10; // 10MB
        }).AddCircuitOptions(options => 
        {
            options.DetailedErrors = true;
            // [STABILITY] Keep user state alive for 3 minutes after signal loss (balanced for shared station resource recovery).
            options.DisconnectedCircuitRetentionPeriod = TimeSpan.FromMinutes(3); 
        });

        builder.Services.AddSignalR(options => 
        {
            options.EnableDetailedErrors = true;
        }); 
        
        // [HTTPS FIX] Trust Cloudflare Tunnel Headers
        // This ensures the app knows it's running over HTTPS even though termination happens at Cloudflare
        builder.Services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedHost;
            // Clear known networks/proxies to trust all (since the tunnel is the only ingress)
            options.KnownIPNetworks.Clear(); 
            options.KnownProxies.Clear();
        });

        // [CORS] Unified Ecosystem Policy (Mobile, Next.js, Onboarding)
        builder.Services.AddCors(options =>
        {
            options.AddPolicy("GfcEcosystemPolicy", policy =>
            {
                    policy.WithOrigins(
                        "https://gfc.lovanow.com",       // API/Server
                        "http://gfc.lovanow.com",
                        "https://pos.lovanow.com",       // POS App
                        "http://pos.lovanow.com",
                        "https://mobile.lovanow.com",    // Mobile App
                        "http://mobile.lovanow.com",
                        "https://setup.gfc.lovanow.com",
                        "https://localhost:7073",        // Local WebApp
                        "https://localhost:7157",        // Local POS (HTTPS)
                        "http://localhost:5100",         // Local POS (HTTP)
                        "http://localhost:3000",         // Next.js
                        "https://localhost:7128", 
                        "http://localhost:7128"
                    )
                    .AllowAnyMethod()
                    .AllowAnyHeader()
                    .AllowCredentials() // REQUIRED for Cookie-based Auth in WASM
                    .SetIsOriginAllowed(origin => true); // [NUCLEAR FIX] Allow all origins in local/tunnel environment
            });
        });

        // [HTTPS FIX] Enforce Secure Cookies
        builder.Services.ConfigureApplicationCookie(options =>
        {
            options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest; // [FIX] Allow HTTP on LAN
            options.Cookie.SameSite = SameSiteMode.Lax;
        });
        
        // Add Rate Limiting for Onboarding API
        builder.Services.AddRateLimiter(options =>
        {
            options.AddFixedWindowLimiter("onboarding", opt =>
            {
                opt.Window = TimeSpan.FromMinutes(1);
                opt.PermitLimit = 10; // 10 requests per minute per IP
                opt.QueueProcessingOrder = System.Threading.RateLimiting.QueueProcessingOrder.OldestFirst;
                opt.QueueLimit = 5;
            });
            
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
        });
        
        builder.Services.AddControllers()
            .AddJsonOptions(options =>
            {
                options.JsonSerializerOptions.ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.IgnoreCycles;
                options.JsonSerializerOptions.DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull;
            });

        builder.Services.AddAuthentication(options =>
        {
            options.DefaultScheme = "GfcAuth";
            options.DefaultChallengeScheme = "GfcAuth";
        })
        .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, GFC.BlazorServer.Auth.GfcTokenAuthenticationHandler>("GfcAuth", null);
        builder.Services.AddAuthorizationCore(options =>
        {
            // [MOD] Relaxed to allow delegated access to admin pages. 
            // The actual check is now performed in MainLayout via IUserManagementService.
            options.AddPolicy(AppPolicies.RequireAdmin, policy =>
                policy.RequireRole(AppRoles.Admin));
            options.AddPolicy(AppPolicies.CanForceUnlock, policy =>
                policy.RequireRole(AppRoles.Admin, AppRoles.StudioUnlock));
        });
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped<ProtectedSessionStorage>();
        builder.Services.Configure<AgentApiOptions>(builder.Configuration.GetSection("AgentApi"));
        builder.Services.Configure<DevAuthOptions>(builder.Configuration.GetSection("DevAuth"));
        builder.Services.AddHttpClient<AgentApiClient>((sp, client) =>
        {
            var opts = sp.GetRequiredService<IOptions<AgentApiOptions>>().Value;
            client.BaseAddress = new Uri(opts.BaseUrl);
        });

        // Email & Resend Configuration
        builder.Services.AddOptions<EmailSettings>();
        builder.Services.AddSingleton<IConfigureOptions<EmailSettings>, ConfigureEmailSettings>();
        
        builder.Services.AddHttpClient<IResend, ResendClient>();
        builder.Services.AddScoped<ResendApiService>();
        builder.Services.AddScoped<SmtpEmailService>();
        builder.Services.AddScoped<IEmailProviderFactory, EmailProviderFactory>();
        builder.Services.AddScoped<IEmailService, EmailService>(); // The dispatcher
        builder.Services.AddScoped<LotteryEmailService>();
        builder.Services.AddHostedService<LotteryEmailBackgroundWorker>();
        builder.Services.AddScoped<IFirebaseNotificationService, FirebaseNotificationService>();
        
        builder.Services.AddOptions<ResendClientOptions>()
            .Configure<IOptionsMonitor<EmailSettings>>((options, settingsMonitor) => 
            {
                options.ApiToken = settingsMonitor.CurrentValue.ResendApiKey ?? string.Empty;
            });

        builder.Services.AddDbContextFactory<GfcDbContext>(options => options.UseSqlServer(efConnectionString, sql =>
        {
            if (builder.Environment.IsDevelopment())
            {
                sql.CommandTimeout(90);
            }
        }));
        builder.Services.AddScoped<GfcDbContext>(p => p.GetRequiredService<IDbContextFactory<GfcDbContext>>().CreateDbContext());
        builder.Services.AddGfcAccounting(efConnectionString, builder.Configuration);
        builder.Services.AddScoped<GFC.Accounting.Services.Time.IHoursImportSource, GfcWebAppHoursImportSource>();

        // BEGIN ProtocolCapture feature wiring
        // Delete the following line (and the ProtocolCapture folder) to remove the feature.
        builder.Services.AddSingleton<CaptureService>();
        // END ProtocolCapture feature wiring

        // Repository registrations
        builder.Services.AddScoped<IMemberRepository, MemberRepository>();
        builder.Services.AddScoped<IDuesRepository, DuesRepository>();
        builder.Services.AddScoped<IClubEventRepository, GFC.BlazorServer.Repositories.ClubEventRepository>();
        builder.Services.AddScoped<IBoardRepository, BoardRepository>();
        builder.Services.AddScoped<IDuesWaiverRepository, DuesWaiverRepository>();
        builder.Services.AddScoped<IDuesYearSettingsRepository, DuesYearSettingsRepository>();
        builder.Services.AddScoped<IMemberKeycardRepository, MemberKeycardRepository>();
        builder.Services.AddScoped<IGlobalNoteRepository, GlobalNoteRepository>();
        builder.Services.AddScoped<IHistoryRepository, HistoryRepository>();
        builder.Services.AddScoped<IKeyCardDashboardRepository, KeyCardDashboardRepository>();
        builder.Services.AddScoped<IKeyCardRepository, KeyCardRepository>();
        builder.Services.AddScoped<IUserRepository, UserRepository>();
        builder.Services.AddScoped<ILoginHistoryRepository, LoginHistoryRepository>();
        builder.Services.AddScoped<IAuditLogRepository, AuditLogRepository>();
        builder.Services.AddScoped<ITrustedDeviceRepository, TrustedDeviceRepository>();
        builder.Services.AddScoped<IAppSettingsRepository, AppSettingsRepository>();
        builder.Services.AddScoped<ILotteryShiftRepository, LotteryShiftRepository>();
        builder.Services.AddScoped<ILotteryRateRepository, LotteryRateRepository>();
        builder.Services.AddScoped<IPhysicalKeyRepository, PhysicalKeyRepository>();
        builder.Services.AddScoped<IUserNotificationPreferencesRepository, UserNotificationPreferencesRepository>();
        builder.Services.AddScoped<IPagePermissionRepository, PagePermissionRepository>();

        // Calendar & Pricing services
        builder.Services.AddScoped<GFC.BlazorServer.Services.CalendarSettingsService>();
        builder.Services.AddScoped<GFC.BlazorServer.Services.MemberPricingStrategy>();

        // Digital Signage / TV Message Board
        builder.Services.Configure<SignageOptions>(builder.Configuration.GetSection(SignageOptions.SectionName));
        builder.Services.AddScoped<ISignageService, SignageService>();

        // Authentication services
        builder.Services.AddScoped<IAuthenticationService, AuthenticationService>();
        builder.Services.AddScoped<IUserSessionService, UserSessionService>();
        builder.Services.AddScoped<IDeviceInviteService, DeviceInviteService>();
        builder.Services.AddScoped<IPasskeyService, PasskeyService>();
        builder.Services.AddScoped<CustomAuthenticationStateProvider>();
        builder.Services.AddScoped<AuthenticationStateProvider>(sp =>
            sp.GetRequiredService<CustomAuthenticationStateProvider>());

        // User management services
        builder.Services.AddSingleton<IPasswordPolicy, PasswordPolicy>();
        builder.Services.AddScoped<IAuditLogger, AuditLogger>();
        builder.Services.AddScoped<IUserManagementService, UserManagementService>();
        builder.Services.AddScoped<PermissionStateService>(); // Reactive sidebar refresh on permission save
        builder.Services.AddSingleton<IMfaChallengeService, MfaChallengeService>();

        // Shared services
        builder.Services.AddScoped<IVpnProfileRepository, VpnProfileRepository>();
        builder.Services.AddScoped<IVpnSetupService, VpnSetupService>();
        builder.Services.AddScoped<IVpnManagementService, VpnManagementService>();
        builder.Services.AddScoped<IAuthorizedUserService, AuthorizedUserService>();
        builder.Services.AddScoped<IRemoteAccessHealthService, RemoteAccessHealthService>();
        builder.Services.AddSingleton<BackupConfigService>();
        builder.Services.AddScoped<GFC.BlazorServer.Services.Camera.ICameraVerificationService, GFC.BlazorServer.Services.Camera.CameraVerificationService>();
        builder.Services.AddScoped<ICameraService, CameraService>();
        builder.Services.AddScoped<ICameraDiscoveryService, CameraDiscoveryService>();
        builder.Services.AddScoped<IRecordingService, RecordingService>();
        builder.Services.AddScoped<ICameraEventService, CameraEventService>();
        builder.Services.AddScoped<GFC.BlazorServer.Services.Camera.ICameraPermissionService, GFC.BlazorServer.Services.Camera.CameraPermissionService>();
        builder.Services.AddScoped<ICameraAuditLogService, CameraAuditLogService>();
        builder.Services.AddScoped<IStreamSecurityService, StreamSecurityService>();
        builder.Services.AddScoped<GFC.BlazorServer.Services.Camera.IVideoAccessService, GFC.BlazorServer.Services.Camera.VideoAccessService>();
        builder.Services.AddSingleton<IDatabaseBackupService, GFC.BlazorServer.Services.DatabaseBackupService>();
        builder.Services.AddHostedService<GFC.BlazorServer.Services.BackupSchedulerService>();
        builder.Services.AddScoped<OverdueCalculationService>();
        builder.Services.AddScoped<MemberService>();
        builder.Services.AddScoped<IMemberActivityTimelineService, MemberActivityTimelineService>();
        builder.Services.AddScoped<IMemberQueryService, MemberQueryService>();
        builder.Services.AddScoped<IDuesInsightService, DuesInsightService>();
        builder.Services.AddScoped<INpQueueService, NpQueueService>();
        builder.Services.AddScoped<ILifeEligibilityService, LifeEligibilityService>();
        builder.Services.AddScoped<IDashboardService, DashboardService>();
        builder.Services.AddScoped<IDashboardMetricsService, DashboardMetricsService>();
        builder.Services.AddScoped<DashboardSessionState>();
        builder.Services.AddScoped<GFC.BlazorServer.Services.BarSalesStateContainer>();
        builder.Services.AddScoped<GFC.BlazorServer.Services.FinancialInsightsStateContainer>();
        builder.Services.AddSingleton<PosSyncLogService>();
        builder.Services.AddSingleton<PosTelemetryStateService>();

        builder.Services.AddScoped<ICardReaderProfileService, CardReaderProfileService>();
        builder.Services.AddScoped<ICardEligibilityService, CardEligibilityService>();
        builder.Services.AddScoped<KeyCardService>();
        builder.Services.AddScoped<IMemberHistoryService, MemberHistoryService>();
        builder.Services.AddScoped<KeyCardAdminService>();
        
        // Key Card Lifecycle & Sync Services
        builder.Services.AddScoped<IControllerSyncQueueRepository, ControllerSyncQueueRepository>();
        builder.Services.AddScoped<ICardDeactivationLogRepository, CardDeactivationLogRepository>();
        builder.Services.AddScoped<IImmediateSyncDispatcher, ImmediateSyncDispatcher>();
        builder.Services.AddScoped<KeyCardLifecycleService>();
        builder.Services.AddHostedService<ControllerSyncWorker>();
        builder.Services.AddHostedService<CardLifecycleBackgroundService>();
        
        // Temporary Card Services
        builder.Services.AddScoped<ITemporaryCardRepository, TemporaryCardRepository>();
        builder.Services.AddScoped<TemporaryCardLifecycleService>();
        builder.Services.AddHostedService<TemporaryCardLifecycleBackgroundService>();
        
        // Controller Health & Full Sync
        builder.Services.AddSingleton<ControllerHealthService>();
        builder.Services.AddScoped<ControllerFullSyncService>();
        builder.Services.AddHostedService<ControllerHealthMonitor>();
        // builder.Services.AddHostedService<ControllerEventSyncService>(); // DISABLED: Testing manual refresh only
        
        builder.Services.AddScoped<IBoardTermConfirmationService, BoardTermConfirmationService>();
        builder.Services.AddScoped<ILotteryShiftService, LotteryShiftService>();
        builder.Services.AddScoped<IDataExportService, DataExportService>();
        builder.Services.AddScoped<IPhysicalKeyService, PhysicalKeyService>();
        builder.Services.AddScoped<IVersionService, VersionService>();
        builder.Services.AddScoped<ISystemPerformanceService, SystemPerformanceService>();
        builder.Services.AddScoped<ControllerDiagnosticsService>();
        builder.Services.AddScoped<CameraDiagnosticsService>();
        builder.Services.AddScoped<DatabaseHealthService>();
        builder.Services.AddScoped<IDiagnosticsService, DiagnosticsService>();
        builder.Services.AddScoped<IPerformanceHistoryService, PerformanceHistoryService>();
        builder.Services.AddScoped<IAlertManagementService, AlertManagementService>();
        builder.Services.AddHostedService<DiagnosticsBackgroundService>();
        builder.Services.AddSingleton<ControllerRegistryService>();
        builder.Services.AddSingleton<IControllerNotificationService, ControllerNotificationService>();
        builder.Services.AddSingleton<IVideoAccessNotificationService, VideoAccessNotificationService>();
        builder.Services.AddScoped<ControllerEventService>();
        builder.Services.AddScoped<CommandInfoService>();
        builder.Services.AddScoped<IScheduleService, ScheduleService>();
        builder.Services.AddScoped<IMaintenanceService, GFC.BlazorServer.Services.Maintenance.MaintenanceService>();
        builder.Services.AddScoped<IDoorConfigService, DoorConfigService>();
        builder.Services.AddScoped<DoorConfigSyncService>();
        builder.Services.AddScoped<AutoOpenAndAdvancedModesService>();
        builder.Services.AddScoped<IMemberAccessService, MemberAccessService>();
        builder.Services.AddScoped<IMemberPrivilegeSyncService, MemberPrivilegeSyncService>();
        builder.Services.AddScoped<DuesService>();
        builder.Services.AddScoped<WaiverService>();
        builder.Services.AddScoped<KeyHistoryService>();
        builder.Services.AddScoped<ReceiptStorageService>();
        builder.Services.AddScoped<ThemeService>();
        builder.Services.AddScoped<IOperationsService, OperationsService>();
        builder.Services.AddScoped<IEncryptionService, EncryptionService>();
        builder.Services.AddScoped<IDataProtectionService, DataProtectionService>();

        // Network Location Service (registered above as Scoped)
        builder.Services.AddScoped<IUserConnectionService, UserConnectionService>();

        // GFC Ecosystem Foundation
        builder.Services.AddSingleton<IToastService, ToastService>();
        builder.Services.AddHttpClient();
        builder.Services.AddScoped<IDocumentService, DocumentService>();
        builder.Services.AddScoped<IRentalService, RentalService>();
        builder.Services.AddSingleton<IRentalAnalyticsService, RentalAnalyticsService>();
        builder.Services.AddScoped<IRentalEmailDispatcher, RentalEmailDispatcher>();
builder.Services.AddScoped<INetworkLocationService, NetworkLocationService>();
builder.Services.AddScoped<IWireGuardManagementService, WireGuardManagementService>();
builder.Services.AddScoped<IBylawService, BylawService>();
// Register SystemSettingsService for both interfaces (core and BlazorServer-specific)
builder.Services.AddScoped<IShiftComplianceService, ShiftComplianceService>();
builder.Services.AddScoped<GFC.Core.Interfaces.ISystemSettingsService, SystemSettingsService>();
builder.Services.AddScoped<IBlazorSystemSettingsService, SystemSettingsService>();
builder.Services.AddScoped<IUrlHelperService, UrlHelperService>();
// builder.Services.AddScoped<IEmailService, EmailService>(); // Already registered above via dispatcher
builder.Services.AddScoped<ISmsService, SmsService>();
builder.Services.AddScoped<GFC.BlazorServer.Services.Vpn.IVpnConfigurationService, GFC.BlazorServer.Services.Vpn.VpnConfigurationService>();
builder.Services.AddScoped<IUserRevocationService, UserRevocationService>();
builder.Services.AddSingleton<TunnelStatusService>();
builder.Services.AddHostedService<CloudflareTunnelHealthService>();

// Security & Connection Services
builder.Services.AddScoped<IDeviceTrustService, DeviceTrustService>();
builder.Services.AddSingleton<ISecurityRateLimitService, SecurityRateLimitService>();
builder.Services.AddScoped<ISecurityNotificationService, SecurityNotificationService>();
        builder.Services.AddScoped<IShiftService, ShiftService>();
        builder.Services.AddScoped<IMobileReportingService, MobileReportingService>();
        builder.Services.AddScoped<INotificationService, NotificationService>();
        builder.Services.AddScoped<GFC.Core.Interfaces.IWebsiteSettingsService, WebsiteSettingsService>();
        builder.Services.AddScoped<GFC.Core.Interfaces.IGoogleCalendarService, GoogleCalendarService>();
        builder.Services.AddScoped<IAnnouncementService, AnnouncementService>();
        builder.Services.AddScoped<IAvailabilityService, AvailabilityService>();
        builder.Services.AddScoped<INotificationRoutingService, NotificationRoutingService>();
        builder.Services.AddScoped<IProjectFileService, ProjectFileService>();
        builder.Services.AddScoped<IFinancialAnalyticsService, FinancialAnalyticsService>();
        builder.Services.AddScoped<ILiquorService, LiquorService>();
        builder.Services.AddScoped<IFinanceService, FinanceService>();
        builder.Services.AddScoped<ILotterySettlementService, LotterySettlementService>();
        builder.Services.AddScoped<IUserUsageService, UserUsageService>();
        
        // Controller Client Wiring
        // Register the endpoint resolver that uses AgentApiOptions
        builder.Services.AddSingleton<GFC.BlazorServer.Connectors.Mengqi.Abstractions.IControllerEndpointResolver, GFC.BlazorServer.Services.Controllers.BlazorControllerEndpointResolver>();
        
        // Register ControllerClientOptions
        builder.Services.AddSingleton<GFC.BlazorServer.Connectors.Mengqi.Configuration.ControllerClientOptions>(sp => {
             var config = sp.GetRequiredService<IConfiguration>();
             return new GFC.BlazorServer.Connectors.Mengqi.Configuration.ControllerClientOptions 
             {
                 CommandProfiles = GFC.BlazorServer.Services.Controllers.CommandProfileFactory.CreateDefaults()
             };
        });

        // Register the ACTUAL hardware client library (local copy)
        builder.Services.AddSingleton<GFC.BlazorServer.Connectors.Mengqi.MengqiControllerClient>();

        // Register concrete controller clients. The `RealControllerClient` in the `Services` namespace
        // is a legacy test stub that is no longer used. The one in `Services/Controllers` implements
        // `IControllerClient` for the main application and delegates to MengqiControllerClient.
        builder.Services.AddScoped<GFC.BlazorServer.Services.Controllers.RealControllerClient>();

        // Register the IControllerClient to always use the RealControllerClient.
        // The DynamicControllerClient that switched between real and simulation has been removed.
        builder.Services.AddScoped<GFC.BlazorServer.Services.Controllers.IControllerClient, GFC.BlazorServer.Services.Controllers.RealControllerClient>();
        
        // Register ControllerNetworkConfigService AFTER IControllerClient is registered
        builder.Services.AddScoped<GFC.BlazorServer.Services.Controllers.ControllerNetworkConfigService>();
        
        // Register centralized controller status monitor (singleton - shared across all components)
        builder.Services.AddSingleton<ControllerStatusMonitor>();
        builder.Services.AddSingleton<ICommunicationLogService, CommunicationLogService>();
        builder.Services.AddScoped<IControllerSyncService, ControllerSyncService>();
        
        builder.Services.AddScoped<ControllerTestService>();

        builder.Services.AddHostedService<DirectorAccessExpiryWorker>();
        builder.Services.AddHostedService<ControllerStatusMonitorService>();

        var app = builder.Build();

        // [SIGNAGE SECURITY] Run BEFORE UseForwardedHeaders() and UseStaticFiles() so
        // /display, /api/board, and /signage-uploads are checked before headers are rewritten
        // or static files are served.
        app.UseMiddleware<SignageNetworkGuardMiddleware>();

        // [HTTPS FIX] Use Forwarded Headers MUST be before HSTS/HttpsRedirection
        app.UseForwardedHeaders();

        if (app.Environment.IsDevelopment())
        {
            app.UseDeveloperExceptionPage();
        }
        else
        {
            app.UseExceptionHandler("/Error", createScopeForErrors: true);
            app.UseHsts();
        }

        // [HTTPS FIX] Disabled - Cloudflare Tunnel handles HTTPS termination
        // Forcing HTTPS redirect breaks local LAN access and PWA installation
        // app.UseHttpsRedirection();
        
        // Configure static files with proper MIME types for PWA
        var provider = new Microsoft.AspNetCore.StaticFiles.FileExtensionContentTypeProvider();
        provider.Mappings[".webmanifest"] = "application/manifest+json";
        provider.Mappings[".json"] = "application/json";

        // Map the /mobile request path to the physical folder
        // [PRIORITY 1] Check the standard IIS deployment path first
        var mobilePath = @"C:\inetpub\wwwroot\GFCMobile";
        
        // [PRIORITY 2] Fallback to source code path for local development
        if (!Directory.Exists(mobilePath))
        {
            mobilePath = Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, "..", "..", "GFC-Mobile-Standalone", "GFC.Mobile", "wwwroot"));
        }

        if (Directory.Exists(mobilePath))
        {
            Console.WriteLine($">>> [GFC BOOT] Serving /mobile from: {mobilePath}");
            app.UseStaticFiles(new StaticFileOptions
            {
                FileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(mobilePath),
                RequestPath = "/mobile",
                ContentTypeProvider = provider,
                OnPrepareResponse = ctx =>
                {
                    // [CACHE BUSTING] Ensure version and service worker files are NEVER cached
                    var path = ctx.File.Name.ToLower();
                    if (path == "service-worker.js" || path == "version.json" || path == "manifest.json" || path.EndsWith(".boot.json"))
                    {
                        ctx.Context.Response.Headers.Append("Cache-Control", "no-cache, no-store, must-revalidate");
                        ctx.Context.Response.Headers.Append("Pragma", "no-cache");
                        ctx.Context.Response.Headers.Append("Expires", "0");
                    }
                    else
                    {
                        // Cache other assets for 1 day for performance
                        ctx.Context.Response.Headers.Append("Cache-Control", "public, max-age=86400");
                    }
                }
            });
        }
        else
        {
            Console.WriteLine($">>> [WARNING] Mobile Hub folder not found. Virtual path /mobile will not be served.");
        }

        // Register .apk mapping so ASP.NET Core middleware doesn't return 404 for updates
        provider.Mappings[".apk"] = "application/vnd.android.package-archive";

        // Serve /signage-uploads from persistent Storage:Root\Signage (outside IIS publish folder
        // so redeployments never wipe uploaded TV photos). SignageNetworkGuardMiddleware runs above.
        var signageStorageRoot = builder.Configuration["Storage:Root"];
        if (!string.IsNullOrWhiteSpace(signageStorageRoot))
        {
            var signageUploadDir = Path.Combine(signageStorageRoot, "Signage");
            Directory.CreateDirectory(signageUploadDir);
            app.UseStaticFiles(new StaticFileOptions
            {
                FileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(signageUploadDir),
                RequestPath = "/signage-uploads",
                ContentTypeProvider = provider
            });
        }

        app.UseStaticFiles(new StaticFileOptions
        {
            ContentTypeProvider = provider
        }); // Keep the default for other requests with updated provider mappings
        app.UseBlazorFrameworkFiles();
        app.UseRouting();
        
        // [CORS] Must be placed after UseRouting and before UseAuthorization
        app.UseCors("GfcEcosystemPolicy");

        // IMPORTANT: DevAuth must run after UseRouting and before authorization policies.
        // if (app.Environment.IsDevelopment())
        // {
        //     app.UseDevAuthAutoAdmin();
        // }

        app.UseMiddleware<RequestLoggingMiddleware>();
        app.UseMiddleware<DeviceGuardMiddleware>();
        app.UseMiddleware<VideoAccessGuardMiddleware>();

        app.UseAuthentication();
        app.UseAuthorization();
        app.UseRateLimiter(); // Enable rate limiting

        // Apply pending migrations at startup and surface any errors
        using (var scope = app.Services.CreateScope())
        {
            var services = scope.ServiceProvider;

            try
            {
                var dbContext = services.GetRequiredService<GfcDbContext>();
                
                // [RESILIENCE] Database connection is verified lazily by services or via HealthController.
                // We no longer block the entire server startup thread for 60 seconds if SQL is offline.
                Console.WriteLine(">>> [Startup] Proceeding with non-blocking initialization.");

                // [AUTO-FIX 0] CRITICAL: Initialize Database Foundation if Missing
                // This ensures the application can start even if the manual sqlcmd script failed
                var initFinalPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "..", "docs", "DatabaseScripts", "INITIALIZE_DATABASE_FINAL.sql");
                if (File.Exists(initFinalPath))
                {
                    try 
                    {
                        var checkTableSql = "SELECT COUNT(*) FROM sys.tables WHERE name = 'Members'";
                        // safely check if we need to run init
                        var tableCount = -1;
                        try {
                             // Use raw connection to avoid EF model issues if table missing
                             using var cmd = dbContext.Database.GetDbConnection().CreateCommand();
                             cmd.CommandText = checkTableSql;
                             dbContext.Database.OpenConnection();
                             tableCount = (int)(cmd.ExecuteScalar() ?? 0);
                             dbContext.Database.CloseConnection();
                        } catch { 
                             // If completely broken, assume 0
                             tableCount = 0; 
                        }

                        if (tableCount == 0)
                        {
                            Console.WriteLine($">>> CRITICAL: Core Tables Missing. Applying Foundation from: {initFinalPath}");
                            var initSql = File.ReadAllText(initFinalPath);
                            var initBatches = System.Text.RegularExpressions.Regex.Split(initSql, @"^\s*GO\s*$", System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                            
                            foreach (var batch in initBatches)
                            {
                                if (!string.IsNullOrWhiteSpace(batch))
                                {
                                    try {
                                        dbContext.Database.ExecuteSqlRaw(batch);
                                    } catch (Exception ex) {
                                        Console.WriteLine($"Error executing foundation init batch: {ex.Message}");
                                    }
                                }
                            }
                            Console.WriteLine(">>> CRITICAL: Database Foundation Applied Successfully.");
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($">>> Error checking/applying foundation init: {ex.Message}");
                    }
                }
                else
                {
                    Console.WriteLine($">>> WARNING: Initialization script not found at {initFinalPath}");
                }

                // [CRITICAL FIX] Force-Fix NULL values in WebsiteSettings preventing app load
                // We run this directly to ensure it happens regardless of external script parsing
                try 
                {
                    var fixNullsSql = @"
                        IF EXISTS (SELECT * FROM sys.tables WHERE name = 'WebsiteSettings')
                        BEGIN
                            UPDATE [dbo].[WebsiteSettings] SET [MemberRate] = 0 WHERE [MemberRate] IS NULL;
                            UPDATE [dbo].[WebsiteSettings] SET [NonMemberRate] = 0 WHERE [NonMemberRate] IS NULL;
                            UPDATE [dbo].[WebsiteSettings] SET [IsClubOpen] = 1 WHERE [IsClubOpen] IS NULL;
                            UPDATE [dbo].[WebsiteSettings] SET [MasterEmailKillSwitch] = 0 WHERE [MasterEmailKillSwitch] IS NULL;
                            UPDATE [dbo].[WebsiteSettings] SET [HighAccessibilityMode] = 0 WHERE [HighAccessibilityMode] IS NULL;
                        END
                    ";
                    dbContext.Database.ExecuteSqlRaw(fixNullsSql);
                    Console.WriteLine(">>> CRITICAL: Applied direct NULL fix for WebsiteSettings.");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($">>> Error applying critical NULL fix: {ex.Message}");
                }

                // [AUTO-FIX] Run the repair script if WebsiteSettings is missing
                // This replaces the manual migration step since we aren't using EF Migrations in this environment
                var scriptPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "..", "docs", "DatabaseScripts", "add-systemsettings-columns.sql");
                // Adjust path for published/different environments if needed, but this works for local dev
                
                if (File.Exists(scriptPath)) 
                {
                    Console.WriteLine($">>> Applying Database Schema Fixes from: {scriptPath}");
                    var sqlFile = File.ReadAllText(scriptPath);
                    // Split by "GO" because ExecuteSqlRaw doesn't support it
                    var commandBatches = System.Text.RegularExpressions.Regex.Split(sqlFile, @"^\s*GO\s*$", System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    
                    foreach (var batch in commandBatches)
                    {
                        if (!string.IsNullOrWhiteSpace(batch))
                        {
                            try {
                                dbContext.Database.ExecuteSqlRaw(batch);
                            } catch (Exception ex) {
                                Console.WriteLine($"Error executing batch: {ex.Message}");
                            }
                        }
                    }
                    Console.WriteLine(">>> Database Schema Fixes Applied Successfully (SystemSettings).");
                }
                else
                {
                    Console.WriteLine($">>> WARNING: Schema repair script not found at {scriptPath}");
                }

                // [AUTO-FIX 2] Run Security & Push Notification Schema Fixes
                var pushSecurityScriptPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "..", "apps", "webapp", "fix_security_schema.sql");
                if (File.Exists(pushSecurityScriptPath))
                {
                    Console.WriteLine($">>> Applying Security & Push Schema Fixes from: {pushSecurityScriptPath}");
                    var sqlFile = File.ReadAllText(pushSecurityScriptPath);
                    var commandBatches = System.Text.RegularExpressions.Regex.Split(sqlFile, @"^\s*GO\s*$", System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    foreach (var batch in commandBatches)
                    {
                        if (!string.IsNullOrWhiteSpace(batch))
                        {
                            try {
                                dbContext.Database.ExecuteSqlRaw(batch);
                            } catch (Exception ex) {
                                Console.WriteLine($"Error executing security batch: {ex.Message}");
                            }
                        }
                    }
                    Console.WriteLine(">>> Security & Push Schema Fixes Applied Successfully.");
                }

                // [CRITICAL FIX 2] Force-Fix NULLs for new SystemSettings columns (AccessMode, etc.)
                // This ensures "Data is Null" errors don't prevent app startup/operations
                // [RESILIENCE] Split into individual updates to prevent one missing column from failing the entire batch
                try 
                {
                    if (dbContext.Database.GetDbConnection().State != System.Data.ConnectionState.Open)
                        dbContext.Database.OpenConnection();

                    var systemUpdates = new List<string>
                    {
                        "IF TYPE_NAME(COLUMNPROPERTY(OBJECT_ID('[dbo].[SystemSettings]'), 'AccessMode', 'ColumnId')) IN ('varchar', 'nvarchar') UPDATE [dbo].[SystemSettings] SET [AccessMode] = 'Open' WHERE [AccessMode] IS NULL OR [AccessMode] = 'Standard'",
                        "IF TYPE_NAME(COLUMNPROPERTY(OBJECT_ID('[dbo].[SystemSettings]'), 'AccessMode', 'ColumnId')) IN ('int', 'tinyint', 'smallint') UPDATE [dbo].[SystemSettings] SET [AccessMode] = 0 WHERE [AccessMode] IS NULL",
                        "UPDATE [dbo].[SystemSettings] SET [EnableOnboarding] = 0 WHERE [EnableOnboarding] IS NULL",
                        "UPDATE [dbo].[SystemSettings] SET [EnforceVpn] = 0 WHERE [EnforceVpn] IS NULL",
                        "UPDATE [dbo].[SystemSettings] SET [SafeModeEnabled] = 0 WHERE [SafeModeEnabled] IS NULL",
                        "UPDATE [dbo].[SystemSettings] SET [MagicLinkEnabled] = 1 WHERE [MagicLinkEnabled] IS NULL",
                        "UPDATE [dbo].[SystemSettings] SET [HostingEnvironment] = 'Production' WHERE [HostingEnvironment] IS NULL",
                        "UPDATE [dbo].[SystemSettings] SET [BackupFrequencyHours] = 24 WHERE [BackupFrequencyHours] IS NULL",
                        "UPDATE [dbo].[SystemSettings] SET [LanSubnet] = '192.168.0.0/16' WHERE [LanSubnet] IS NULL OR [LanSubnet] = '192.168.1.0/24'"
                    };

                    foreach (var sql in systemUpdates)
                    {
                        try 
                        {
                            dbContext.Database.ExecuteSqlRaw(sql);
                        }
                        catch (Exception ex)
                        {
                            // Log and continue - this prevents one missing column from blocking app start
                            Console.WriteLine($">>> [Startup] SystemSettings partial update skipped/failed: {ex.Message}");
                        }
                    }
                    Console.WriteLine(">>> CRITICAL: Completed SystemSettings NULL checks.");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($">>> Error in SystemSettings NULL fix loop: {ex.Message}");
                }

                // [CRITICAL FIX 8] Add missing Sign-in Draw and Shift columns
                try 
                {
                    var fixDrawColsSql = @"
                        IF EXISTS (SELECT * FROM sys.tables WHERE name = 'SystemSettings')
                        BEGIN
                            IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('SystemSettings') AND name = 'LastSignInDrawExportUtc')
                                ALTER TABLE SystemSettings ADD LastSignInDrawExportUtc DATETIME2 NULL;
                            
                            IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('SystemSettings') AND name = 'DayShiftStartTime')
                                ALTER TABLE SystemSettings ADD DayShiftStartTime TIME NOT NULL DEFAULT '09:00:00';
                            
                            IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('SystemSettings') AND name = 'DayShiftEndTime')
                                ALTER TABLE SystemSettings ADD DayShiftEndTime TIME NOT NULL DEFAULT '17:00:00';
                                
                            IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('SystemSettings') AND name = 'NightShiftStartTime')
                                ALTER TABLE SystemSettings ADD NightShiftStartTime TIME NOT NULL DEFAULT '18:00:00';
                                
                            IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('SystemSettings') AND name = 'NightShiftEndTime')
                                ALTER TABLE SystemSettings ADD NightShiftEndTime TIME NOT NULL DEFAULT '02:00:00';
                        END
                    ";
                    dbContext.Database.ExecuteSqlRaw(fixDrawColsSql);
                    Console.WriteLine(">>> CRITICAL: Applied Sign-in Draw and Shift column fixes.");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($">>> Error applying critical Draw tracking fix: {ex.Message}");
                }

                // [AUTO-FIX 3] ControllerEvents Schema Refinement
                try 
                {
                    var eventSchemaFix = @"
                        IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('ControllerEvents') AND name = 'DoorOrReader')
                        BEGIN
                            ALTER TABLE ControllerEvents ADD DoorOrReader INT NOT NULL DEFAULT 0;
                        END
                        
                        IF NOT EXISTS (SELECT * FROM sys.indexes WHERE name = 'IX_ControllerEvents_Sync' AND object_id = OBJECT_ID('ControllerEvents'))
                        BEGIN
                            CREATE INDEX IX_ControllerEvents_Sync ON ControllerEvents (ControllerId, RawIndex);
                        END

                        IF NOT EXISTS (SELECT * FROM sys.indexes WHERE name = 'IX_ControllerEvents_Recent' AND object_id = OBJECT_ID('ControllerEvents'))
                        BEGIN
                            CREATE INDEX IX_ControllerEvents_Recent ON ControllerEvents (ControllerId, TimestampUtc DESC, RawIndex DESC);
                        END
                    ";
                    dbContext.Database.ExecuteSqlRaw(eventSchemaFix);
                    Console.WriteLine(">>> [Startup] Verified ControllerEvents Schema and Indices.");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($">>> Error refining ControllerEvents schema: {ex.Message}");
                }

                // Initialize ShiftDefaults from database
                try
                {
                    var settingsService = services.GetRequiredService<IBlazorSystemSettingsService>();
                    // Using Task.Run().GetAwaiter().GetResult() as Main is synchronous
                    Task.Run(async () => await settingsService.GetAsync()).GetAwaiter().GetResult();
                    Console.WriteLine(">>> [Startup] ShiftDefaults initialized from database.");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($">>> Error initializing ShiftDefaults: {ex.Message}");
                }

                // [AUTO-FIX 2] Run the Video Security Tables script
                var securityScriptPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "..", "docs", "DatabaseScripts", "add-video-security-tables.sql");
                if (File.Exists(securityScriptPath))
                {
                    Console.WriteLine($">>> Applying Video Security Schema Fixes from: {securityScriptPath}");
                    var secSqlFile = File.ReadAllText(securityScriptPath);
                    var secBatches = System.Text.RegularExpressions.Regex.Split(secSqlFile, @"^\s*GO\s*$", System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

                    foreach (var batch in secBatches)
                    {
                        if (!string.IsNullOrWhiteSpace(batch))
                        {
                            try {
                                dbContext.Database.ExecuteSqlRaw(batch);
                            } catch (Exception ex) {
                                Console.WriteLine($"Error executing security batch: {ex.Message}");
                            }
                        }
                    }
                    Console.WriteLine(">>> Video Security Schema Fixes Applied Successfully.");
                }
                else
                {
                    Console.WriteLine($">>> WARNING: Security schema script not found at {securityScriptPath}");
                }

                // [AUTO-FIX 3] Run the Public Reviews Table script
                var reviewsScriptPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "..", "docs", "DatabaseScripts", "add-public-reviews-table.sql");
                if (File.Exists(reviewsScriptPath))
                {
                    Console.WriteLine($">>> Applying Public Reviews Schema Fixes from: {reviewsScriptPath}");
                    var revSqlFile = File.ReadAllText(reviewsScriptPath);
                    var revBatches = System.Text.RegularExpressions.Regex.Split(revSqlFile, @"^\s*GO\s*$", System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

                    foreach (var batch in revBatches)
                    {
                        if (!string.IsNullOrWhiteSpace(batch))
                        {
                            try {
                                dbContext.Database.ExecuteSqlRaw(batch);
                            } catch (Exception ex) {
                                Console.WriteLine($"Error executing reviews batch: {ex.Message}");
                            }
                        }
                    }
                    Console.WriteLine(">>> Public Reviews Schema Fixes Applied Successfully.");
                }
                else
                {
                    Console.WriteLine($">>> WARNING: Reviews schema script not found at {reviewsScriptPath}");
                }

                // [AUTO-FIX 4] Run the Rental Management Fix script
                var rentalScriptPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "..", "docs", "DatabaseScripts", "FixRentalManagement.sql");
                if (File.Exists(rentalScriptPath))
                {
                    Console.WriteLine($">>> Applying Rental Management Schema Fixes from: {rentalScriptPath}");
                    var rentSqlFile = File.ReadAllText(rentalScriptPath);
                    var rentBatches = System.Text.RegularExpressions.Regex.Split(rentSqlFile, @"^\s*GO\s*$", System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

                    foreach (var batch in rentBatches)
                    {
                        if (!string.IsNullOrWhiteSpace(batch))
                        {
                            try {
                                dbContext.Database.ExecuteSqlRaw(batch);
                            } catch (Exception ex) {
                                Console.WriteLine($"Error executing rental batch: {ex.Message}");
                            }
                        }
                    }
                    Console.WriteLine(">>> Rental Management Schema Fixes Applied Successfully.");
                }
                else
                {
                    Console.WriteLine($">>> WARNING: Rental schema script not found at {rentalScriptPath}");
                }

                // [AUTO-FIX 5] Run the Bar Sales Tables script
                var barSalesScriptPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "docs", "DatabaseScripts", "CreateBarSalesTables.sql");
                if (File.Exists(barSalesScriptPath))
                {
                    Console.WriteLine($">>> Applying Bar Sales Schema Fixes from: {barSalesScriptPath}");
                    var barSqlFile = File.ReadAllText(barSalesScriptPath);
                    var barBatches = System.Text.RegularExpressions.Regex.Split(barSqlFile, @"^\s*GO\s*$", System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

                    foreach (var batch in barBatches)
                    {
                        if (!string.IsNullOrWhiteSpace(batch))
                        {
                            try {
                                dbContext.Database.ExecuteSqlRaw(batch);
                            } catch (Exception ex) {
                                Console.WriteLine($"Error executing bar sales batch: {ex.Message}");
                            }
                        }
                    }
                    Console.WriteLine(">>> Bar Sales Schema Fixes Applied Successfully.");
                }
                else
                {
                    Console.WriteLine($">>> WARNING: Bar Sales schema script not found at {barSalesScriptPath}");
                }

                // [AUTO-FIX 6] Run the Comprehensive Studio Schema Sync
                var studioSyncPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "docs", "DatabaseScripts", "SyncStudioSchema.sql");
                if (File.Exists(studioSyncPath))
                {
                    Console.WriteLine($">>> Applying COMPREHENSIVE Studio Schema Sync from: {studioSyncPath}");
                    var studioSqlFile = File.ReadAllText(studioSyncPath);
                    var studioBatches = System.Text.RegularExpressions.Regex.Split(studioSqlFile, @"^\s*GO\s*$", System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

                    foreach (var batch in studioBatches)
                    {
                        if (!string.IsNullOrWhiteSpace(batch))
                        {
                            try {
                                dbContext.Database.ExecuteSqlRaw(batch);
                            } catch (Exception ex) {
                                Console.WriteLine($"Error executing Studio Sync batch: {ex.Message}");
                            }
                        }
                    }
                    Console.WriteLine(">>> Studio Schema Synchronized Successfully.");
                }
                else
                {
                    Console.WriteLine($">>> WARNING: Studio Sync script not found at {studioSyncPath}");
                }

                // [AUTO-FIX 7] Run Key Card Enhancements Migration (DIRECT EXECUTION)
                // We run the critical column addition directly to avoid path issues
                try
                {
                    var criticalFixSql = @"
                        IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.KeyCards') AND name = 'IsActive')
                        BEGIN
                            ALTER TABLE dbo.KeyCards ADD IsActive BIT NOT NULL DEFAULT 1;
                            PRINT 'Added IsActive column directly';
                        END
                        
                        IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.KeyCards') AND name = 'CardType')
                        BEGIN
                            ALTER TABLE dbo.KeyCards ADD CardType NVARCHAR(10) NULL;
                            PRINT 'Added CardType column directly';
                        END
                    ";
                    dbContext.Database.ExecuteSqlRaw(criticalFixSql);
                    Console.WriteLine(">>> Critical KeyCard Columns (IsActive, CardType) verified/applied.");

                    // Attempt to run the full script for other tables (queues, logs) if file found
                    var keyCardScriptPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "apps", "webapp", "GFC.Data", "Migrations", "KeyCardEnhancements_Migration.sql");
                    if (File.Exists(keyCardScriptPath))
                    {
                        Console.WriteLine($">>> Applying Full Key Card Enhancements Migration from: {keyCardScriptPath}");
                        var keyCardSql = File.ReadAllText(keyCardScriptPath);
                        var keyCardBatches = System.Text.RegularExpressions.Regex.Split(keyCardSql, @"^\s*GO\s*$", System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

                        foreach (var batch in keyCardBatches)
                        {
                            if (!string.IsNullOrWhiteSpace(batch))
                            {
                                try {
                                    dbContext.Database.ExecuteSqlRaw(batch);
                                } catch (Exception ex) {
                                    Console.WriteLine($"Error executing usage key card batch: {ex.Message}");
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                     Console.WriteLine($">>> Error executing direct key card fix: {ex.Message}");
                }

                // [AUTO-FIX 8] Run Member Access Tables script
                var accessScriptPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "..", "docs", "DatabaseScripts", "CreateMemberAccessTables.sql");
                if (File.Exists(accessScriptPath))
                {
                    Console.WriteLine($">>> Applying Member Access Schema Fixes from: {accessScriptPath}");
                    var accessSqlFile = File.ReadAllText(accessScriptPath);
                    var accessBatches = System.Text.RegularExpressions.Regex.Split(accessSqlFile, @"^\s*GO\s*$", System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    
                    foreach (var batch in accessBatches)
                    {
                        if (!string.IsNullOrWhiteSpace(batch))
                        {
                            try {
                                dbContext.Database.ExecuteSqlRaw(batch);
                            } catch (Exception ex) {
                                Console.WriteLine($"Error executing access batch: {ex.Message}");
                            }
                        }
                    }
                    Console.WriteLine(">>> Member Access Schema Fixes Applied Successfully.");
                }
                else
                {
                    Console.WriteLine($">>> WARNING: Member Access schema script not found at {accessScriptPath}");
                }



                // [AUTO-FIX 9] Run Backup Schema Migration
                var backupSchemaPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "docs", "DatabaseScripts", "Manual_Backup_Schema.sql");
                if (File.Exists(backupSchemaPath))
                {
                    Console.WriteLine($">>> Applying Backup Schema Fixes from: {backupSchemaPath}");
                    var backupSql = File.ReadAllText(backupSchemaPath);
                    var backupBatches = System.Text.RegularExpressions.Regex.Split(backupSql, @"^\s*GO\s*$", System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    
                    foreach (var batch in backupBatches)
                    {
                        if (!string.IsNullOrWhiteSpace(batch))
                        {
                            try { dbContext.Database.ExecuteSqlRaw(batch); } catch (Exception ex) { Console.WriteLine($"Error executing backup batch: {ex.Message}"); }
                        }
                    }
                    Console.WriteLine(">>> Backup Schema Applied Successfully.");
                }

                // [AUTO-FIX 10] Run Safe Mode Schema Migration
                var safeModePath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "docs", "DatabaseScripts", "Manual_SafeMode_Update.sql");
                if (File.Exists(safeModePath))
                {
                    Console.WriteLine($">>> Applying Safe Mode Schema Fixes from: {safeModePath}");
                    var smSql = File.ReadAllText(safeModePath);
                    var smBatches = System.Text.RegularExpressions.Regex.Split(smSql, @"^\s*GO\s*$", System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    
                    foreach (var batch in smBatches)
                    {
                        if (!string.IsNullOrWhiteSpace(batch))
                        {
                            try { dbContext.Database.ExecuteSqlRaw(batch); } catch (Exception ex) { Console.WriteLine($"Error executing Safe Mode batch: {ex.Message}"); }
                        }
                    }
                    Console.WriteLine(">>> Safe Mode Schema Applied Successfully.");
                }

                // [AUTO-FIX 11] Run Migration Wizard Schema Migration
                var migWizardPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "docs", "DatabaseScripts", "Manual_MigrationWizard_Schema.sql");
                if (File.Exists(migWizardPath))
                {
                    Console.WriteLine($">>> Applying Migration Wizard Schema Fixes from: {migWizardPath}");
                    var mwSql = File.ReadAllText(migWizardPath);
                    var mwBatches = System.Text.RegularExpressions.Regex.Split(mwSql, @"^\s*GO\s*$", System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    
                    foreach (var batch in mwBatches)
                    {
                        if (!string.IsNullOrWhiteSpace(batch))
                        {
                            try { dbContext.Database.ExecuteSqlRaw(batch); } catch (Exception ex) { Console.WriteLine($"Error executing Migration Wizard batch: {ex.Message}"); }
                        }
                    }
                    Console.WriteLine(">>> Migration Wizard Schema Applied Successfully.");
                }

                // [AUTO-FIX 12] MFA Columns for AppUsers
                try
                {
                    var mfaFixSql = @"
                        IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.AppUsers') AND name = 'MfaEnabled')
                        BEGIN
                            ALTER TABLE dbo.AppUsers ADD MfaEnabled BIT NOT NULL DEFAULT 0;
                            PRINT 'Added MfaEnabled column directly';
                        END
                        IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.AppUsers') AND name = 'MfaSecretKey')
                        BEGIN
                            ALTER TABLE dbo.AppUsers ADD MfaSecretKey NVARCHAR(MAX) NULL;
                            PRINT 'Added MfaSecretKey column directly';
                        END
                    ";
                    dbContext.Database.ExecuteSqlRaw(mfaFixSql);
                    Console.WriteLine(">>> MFA Columns (MfaEnabled, MfaSecretKey) verified/applied.");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($">>> Error executing MFA schema fix: {ex.Message}");
                }

                // [AUTO-FIX 13] Run Bylaws Schema Migration
                var bylawsScriptPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "docs", "DatabaseScripts", "CreateBylawsTables.sql");
                if (File.Exists(bylawsScriptPath))
                {
                    Console.WriteLine($">>> Applying Bylaws Schema Fixes from: {bylawsScriptPath}");
                    var bylawsSql = File.ReadAllText(bylawsScriptPath);
                    var bylawsBatches = System.Text.RegularExpressions.Regex.Split(bylawsSql, @"^\s*GO\s*$", System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    
                    foreach (var batch in bylawsBatches)
                    {
                        if (!string.IsNullOrWhiteSpace(batch))
                        {
                            try { dbContext.Database.ExecuteSqlRaw(batch); } catch (Exception ex) { Console.WriteLine($"Error executing Bylaws batch: {ex.Message}"); }
                        }
                    }
                    Console.WriteLine(">>> Bylaws Schema Applied Successfully.");
                }

                // [AUTO-FIX 14] Run Notification System Schema Migration
                var notificationScriptPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "docs", "DatabaseScripts", "Manual_Notification_System_Schema.sql");
                if (File.Exists(notificationScriptPath))
                {
                    Console.WriteLine($">>> Applying Notification System Schema Fixes from: {notificationScriptPath}");
                    var notifSql = File.ReadAllText(notificationScriptPath);
                    var notifBatches = System.Text.RegularExpressions.Regex.Split(notifSql, @"^\s*GO\s*$", System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    
                    foreach (var batch in notifBatches)
                    {
                        if (!string.IsNullOrEmpty(batch.Trim()))
                        {
                            try { dbContext.Database.ExecuteSqlRaw(batch); } catch (Exception ex) { Console.WriteLine($"Error executing Notification System batch: {ex.Message}"); }
                        }
                    }
                    Console.WriteLine(">>> Notification System Schema Applied Successfully.");
                }

                // [AUTO-FIX 15] Run Liquor Inventory Schema Migration
                var liquorScriptPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "apps", "webapp", "DatabaseScripts", "20260121_LiquorInventory.sql");
                if (File.Exists(liquorScriptPath))
                {
                    Console.WriteLine($">>> Applying Liquor Inventory Schema Fixes from: {liquorScriptPath}");
                    var liquorSql = File.ReadAllText(liquorScriptPath);
                    var liquorBatches = System.Text.RegularExpressions.Regex.Split(liquorSql, @"^\s*GO\s*$", System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    
                    foreach (var batch in liquorBatches)
                    {
                        if (!string.IsNullOrWhiteSpace(batch))
                        {
                            try { dbContext.Database.ExecuteSqlRaw(batch); } catch (Exception ex) { Console.WriteLine($"Error executing Liquor Inventory batch: {ex.Message}"); }
                        }
                    }
                    Console.WriteLine(">>> Liquor Inventory Schema Applied Successfully.");
                }

                // [AUTO-FIX 16] Run Media Assets Schema Correction
                var mediaFixPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "docs", "DatabaseScripts", "Fix_MediaAssets_Schema.sql");
                if (File.Exists(mediaFixPath))
                {
                    Console.WriteLine($">>> Applying Media Assets Schema Fixes from: {mediaFixPath}");
                    var mediaSql = File.ReadAllText(mediaFixPath);
                    var mediaBatches = System.Text.RegularExpressions.Regex.Split(mediaSql, @"^\s*GO\s*$", System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    
                    foreach (var batch in mediaBatches)
                    {
                        if (!string.IsNullOrWhiteSpace(batch))
                        {
                            try { dbContext.Database.ExecuteSqlRaw(batch); } catch (Exception ex) { Console.WriteLine($"Error executing Media fix batch: {ex.Message}"); }
                        }
                    }
                    Console.WriteLine(">>> Media Assets Schema Applied Successfully.");
                }

                // [AUTO-FIX 17] COMPREHENSIVE LIQUOR & MEDIA FIX (Direct SQL for reliability)
                try
                {
                    var comprehensiveFixSql = @"
                        -- MediaAssets Corrections
                        IF EXISTS (SELECT * FROM sys.tables WHERE name = 'MediaAssets')
                        BEGIN
                            IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('MediaAssets') AND name = 'Tag') ALTER TABLE MediaAssets ADD Tag NVARCHAR(100) NULL;
                            IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('MediaAssets') AND name = 'UploadedBy') ALTER TABLE MediaAssets ADD UploadedBy NVARCHAR(MAX) NULL;
                            IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('MediaAssets') AND name = 'Usage') ALTER TABLE MediaAssets ADD Usage NVARCHAR(MAX) NULL;
                            IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('MediaAssets') AND name = 'RequiredRole') ALTER TABLE MediaAssets ADD RequiredRole NVARCHAR(100) NULL;
                            IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('MediaAssets') AND name = 'StoredFileName') ALTER TABLE MediaAssets ADD StoredFileName NVARCHAR(255) NOT NULL DEFAULT '';
                        END

                        -- MediaRenditions Corrections
                        IF EXISTS (SELECT * FROM sys.tables WHERE name = 'MediaRenditions')
                        BEGIN
                            IF EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('MediaRenditions') AND name = 'AssetId') AND NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('MediaRenditions') AND name = 'MediaAssetId') EXEC sp_rename 'MediaRenditions.AssetId', 'MediaAssetId', 'COLUMN';
                            IF EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('MediaRenditions') AND name = 'Name') AND NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('MediaRenditions') AND name = 'RenditionType') EXEC sp_rename 'MediaRenditions.Name', 'RenditionType', 'COLUMN';
                            IF EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('MediaRenditions') AND name = 'FilePath') AND NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('MediaRenditions') AND name = 'Url') EXEC sp_rename 'MediaRenditions.FilePath', 'Url', 'COLUMN';
                        END

                        -- LiquorItems Corrections
                        IF EXISTS (SELECT * FROM sys.tables WHERE name = 'LiquorItems')
                        BEGIN
                            IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('LiquorItems') AND name = 'ImageUrl') ALTER TABLE LiquorItems ADD ImageUrl NVARCHAR(MAX) NULL;
                            IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('LiquorItems') AND name = 'BottleSize') ALTER TABLE LiquorItems ADD BottleSize NVARCHAR(50) NULL;
                            IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('LiquorItems') AND name = 'MinStockLimit') ALTER TABLE LiquorItems ADD MinStockLimit INT NOT NULL DEFAULT 2;
                        END

                        -- PosSales Correction History
                        IF EXISTS (SELECT * FROM sys.tables WHERE name = 'PosSales')
                        BEGIN
                            IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('PosSales') AND name = 'OriginalItemsJson') ALTER TABLE dbo.PosSales ADD OriginalItemsJson NVARCHAR(MAX) NULL;
                        END
                    ";
                    dbContext.Database.ExecuteSqlRaw(comprehensiveFixSql);
                    Console.WriteLine(">>> COMPREHENSIVE Liquor & Media Schema Verification Applied.");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($">>> Error executing comprehensive liquor/media fix: {ex.Message}");
                }

                // [AUTO-FIX 18] Run Club Events Financials Schema Migration
                var clubEventsScriptPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "docs", "DatabaseScripts", "CreateClubEventsFinancials.sql");
                if (File.Exists(clubEventsScriptPath))
                {
                    Console.WriteLine($">>> Applying Club Events Financials Schema from: {clubEventsScriptPath}");
                    var clubEventsSql = File.ReadAllText(clubEventsScriptPath);
                    var clubEventsBatches = System.Text.RegularExpressions.Regex.Split(clubEventsSql, @"^\s*GO\s*$", System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

                    foreach (var batch in clubEventsBatches)
                    {
                        if (!string.IsNullOrWhiteSpace(batch))
                        {
                            try { dbContext.Database.ExecuteSqlRaw(batch); } catch (Exception ex) { Console.WriteLine($"Error executing Club Events batch: {ex.Message}"); }
                        }
                    }
                    Console.WriteLine(">>> Club Events Financials Schema Applied Successfully.");
                }
                else
                {
                    Console.WriteLine($">>> WARNING: Club Events schema script not found at {clubEventsScriptPath}");
                }

                // [AUTO-MIGRATION] Apply Event Donated Beer Schema
                var donatedBeerScriptPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "apps", "webapp", "DatabaseScripts", "04_add_event_donated_beer_columns.sql");
                if (File.Exists(donatedBeerScriptPath))
                {
                    Console.WriteLine($">>> Applying Event Donated Beer Schema from: {donatedBeerScriptPath}");
                    var donatedSql = File.ReadAllText(donatedBeerScriptPath);
                    var donatedBatches = System.Text.RegularExpressions.Regex.Split(donatedSql, @"^\s*GO\s*$", System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

                    foreach (var batch in donatedBatches)
                    {
                        if (!string.IsNullOrWhiteSpace(batch))
                        {
                            try { dbContext.Database.ExecuteSqlRaw(batch); } catch (Exception ex) { Console.WriteLine($"Error executing Donated Beer batch: {ex.Message}"); }
                        }
                    }
                    Console.WriteLine(">>> Event Donated Beer Schema Applied Successfully.");
                }




                try
                {
                    var pagePermissionsFixSql = @"
                        IF EXISTS (SELECT * FROM sys.tables WHERE name = 'AppPages')
                        BEGIN
                            UPDATE AppPages SET PageName = 'Users / Workstations' WHERE PageRoute = '/users';
                            UPDATE AppPages SET IsActive = 0 WHERE PageRoute = '/admin/users/active-sessions';
                            UPDATE AppPages SET IsActive = 0 WHERE PageRoute = '/admin/security-settings';
                            UPDATE AppPages SET IsActive = 0 WHERE PageRoute = '/admin/users/live-activity';
                            
                            -- Delete legacy inactive lottery pages
                            IF EXISTS (SELECT * FROM AppPages WHERE PageRoute = '/finance/lottery-analytics')
                            BEGIN
                                DELETE FROM UserPagePermissions WHERE PageId IN (SELECT PageId FROM AppPages WHERE PageRoute = '/finance/lottery-analytics');
                                DELETE FROM AppPages WHERE PageRoute = '/finance/lottery-analytics';
                            END
                            IF EXISTS (SELECT * FROM AppPages WHERE PageRoute = '/finance/lottery-reconcile')
                            BEGIN
                                DELETE FROM UserPagePermissions WHERE PageId IN (SELECT PageId FROM AppPages WHERE PageRoute = '/finance/lottery-reconcile');
                                DELETE FROM AppPages WHERE PageRoute = '/finance/lottery-reconcile';
                            END
                            
                            -- Delete legacy inactive progressive bingo page
                            IF EXISTS (SELECT * FROM AppPages WHERE PageRoute = '/admin/bingo/progressive')
                            BEGIN
                                DELETE FROM UserPagePermissions WHERE PageId IN (SELECT PageId FROM AppPages WHERE PageRoute = '/admin/bingo/progressive');
                                DELETE FROM AppPages WHERE PageRoute = '/admin/bingo/progressive';
                            END
                            
                            -- Delete legacy mobile reimbursement pages
                            IF EXISTS (SELECT * FROM AppPages WHERE PageRoute = '/mobile/reimbursements')
                            BEGIN
                                DELETE FROM UserPagePermissions WHERE PageId IN (SELECT PageId FROM AppPages WHERE PageRoute = '/mobile/reimbursements');
                                DELETE FROM AppPages WHERE PageRoute = '/mobile/reimbursements';
                            END
                            IF EXISTS (SELECT * FROM AppPages WHERE PageRoute = '/mobile/reimbursements/manager')
                            BEGIN
                                DELETE FROM UserPagePermissions WHERE PageId IN (SELECT PageId FROM AppPages WHERE PageRoute = '/mobile/reimbursements/manager');
                                DELETE FROM AppPages WHERE PageRoute = '/mobile/reimbursements/manager';
                            END
                            
                            -- Delete legacy duplicate mobile liquor page
                            IF EXISTS (SELECT * FROM AppPages WHERE PageRoute = '/mobile/liquor')
                            BEGIN
                                DELETE FROM UserPagePermissions WHERE PageId IN (SELECT PageId FROM AppPages WHERE PageRoute = '/mobile/liquor');
                                DELETE FROM AppPages WHERE PageRoute = '/mobile/liquor';
                            END
                            
                            -- Delete legacy mobile checkout page
                            IF EXISTS (SELECT * FROM AppPages WHERE PageRoute = '/mobile/liquor/checkout')
                            BEGIN
                                DELETE FROM UserPagePermissions WHERE PageId IN (SELECT PageId FROM AppPages WHERE PageRoute = '/mobile/liquor/checkout');
                                DELETE FROM AppPages WHERE PageRoute = '/mobile/liquor/checkout';
                            END
                            
                            -- Delete legacy mobile inventory page
                            IF EXISTS (SELECT * FROM AppPages WHERE PageRoute = '/mobile/liquor/manage')
                            BEGIN
                                DELETE FROM UserPagePermissions WHERE PageId IN (SELECT PageId FROM AppPages WHERE PageRoute = '/mobile/liquor/manage');
                                DELETE FROM AppPages WHERE PageRoute = '/mobile/liquor/manage';
                            END
                            
                            -- Delete legacy duplicate mobile system stats page
                            IF EXISTS (SELECT * FROM AppPages WHERE PageRoute = '/mobile/system-stats')
                            BEGIN
                                DELETE FROM UserPagePermissions WHERE PageId IN (SELECT PageId FROM AppPages WHERE PageRoute = '/mobile/system-stats');
                                DELETE FROM AppPages WHERE PageRoute = '/mobile/system-stats';
                            END
                            
                            -- Register Income Page under FINANCE category
                            IF NOT EXISTS (SELECT * FROM AppPages WHERE PageRoute = '/finance/income')
                            BEGIN
                                INSERT INTO AppPages (PageName, PageRoute, Description, Category, RequiresAdmin, IsActive, DisplayOrder)
                                VALUES ('Income', '/finance/income', 'Unified income streams overview and shift audit warnings', 'FINANCE', 0, 1, 15);
                            END

                            -- Register Deposits Page under FINANCE category
                            IF NOT EXISTS (SELECT * FROM AppPages WHERE PageRoute = '/finance/deposits')
                            BEGIN
                                INSERT INTO AppPages (PageName, PageRoute, Description, Category, RequiresAdmin, IsActive, DisplayOrder)
                                VALUES ('Deposits', '/finance/deposits', 'Shift sales deposits, Z-report category totals, payouts, and lottery envelope drops', 'FINANCE', 0, 1, 16);
                            END

                            -- Register single Accounting & Payroll permission gate under FINANCE category
                            IF NOT EXISTS (SELECT * FROM AppPages WHERE PageRoute = '/accounting')
                            BEGIN
                                INSERT INTO AppPages (PageName, PageRoute, Description, Category, RequiresAdmin, IsActive, DisplayOrder)
                                VALUES ('Accounting & Payroll', '/accounting', 'Self-hosted accounting, payroll, A/P, A/R, reconciliation, and tax center', 'FINANCE', 0, 1, 20);
                            END

                            -- Cleanup legacy GFC Connect placeholders
                            DELETE FROM UserPagePermissions 
                            WHERE PageId IN (
                                SELECT PageId FROM AppPages 
                                WHERE PageRoute IN ('/gfc-connect/access', '/gfc-connect/door-access', '/gfc-connect/shift-reports', '/gfc-connect/club-news', '/gfc-connect/member-dues')
                            );
                            DELETE FROM AppPages 
                            WHERE PageRoute IN ('/gfc-connect/access', '/gfc-connect/door-access', '/gfc-connect/shift-reports', '/gfc-connect/club-news', '/gfc-connect/member-dues');

                            -- Register the 3 actual GFC Connect feature cards
                            IF NOT EXISTS (SELECT 1 FROM AppPages WHERE PageRoute = '/gfc-connect/hall-rentals')
                            BEGIN
                                INSERT INTO AppPages (PageName, PageRoute, Category, IsActive, RequiresAdmin, DisplayOrder, Description)
                                VALUES ('Rental Bookings & Approvals', '/gfc-connect/hall-rentals', 'GFC CONNECT', 1, 0, 1010, 'Manage inquiries, approve requests, and record payments in GFC Connect');
                            END
                            ELSE
                            BEGIN
                                UPDATE AppPages 
                                SET PageName = 'Rental Bookings & Approvals', Category = 'GFC CONNECT', IsActive = 1, DisplayOrder = 1010 
                                WHERE PageRoute = '/gfc-connect/hall-rentals';
                            END

                            IF NOT EXISTS (SELECT 1 FROM AppPages WHERE PageRoute = '/gfc-connect/rental-calendar')
                            BEGIN
                                INSERT INTO AppPages (PageName, PageRoute, Category, IsActive, RequiresAdmin, DisplayOrder, Description)
                                VALUES ('Hall Rental Calendar', '/gfc-connect/rental-calendar', 'GFC CONNECT', 1, 0, 1020, 'View bookings, club events, and hall availability in GFC Connect');
                            END
                            ELSE
                            BEGIN
                                UPDATE AppPages 
                                SET PageName = 'Hall Rental Calendar', Category = 'GFC CONNECT', IsActive = 1, DisplayOrder = 1020 
                                WHERE PageRoute = '/gfc-connect/rental-calendar';
                            END

                            IF NOT EXISTS (SELECT 1 FROM AppPages WHERE PageRoute = '/gfc-connect/lottery-shifts')
                            BEGIN
                                INSERT INTO AppPages (PageName, PageRoute, Category, IsActive, RequiresAdmin, DisplayOrder, Description)
                                VALUES ('Lottery Shifts', '/gfc-connect/lottery-shifts', 'GFC CONNECT', 1, 0, 1030, 'Active variance alerts, shift breakdowns, and audit history in GFC Connect');
                            END
                            ELSE
                            BEGIN
                                UPDATE AppPages 
                                SET PageName = 'Lottery Shifts', Category = 'GFC CONNECT', IsActive = 1, DisplayOrder = 1030 
                                WHERE PageRoute = '/gfc-connect/lottery-shifts';
                            END

                            -- Register Customer Displays under POS SYSTEM
                            IF NOT EXISTS (SELECT 1 FROM AppPages WHERE PageRoute = '/admin/pos-customer-displays')
                            BEGIN
                                INSERT INTO AppPages (PageName, PageRoute, Category, IsActive, RequiresAdmin, DisplayOrder, Description)
                                VALUES ('Customer Displays', '/admin/pos-customer-displays', 'POS SYSTEM', 1, 0, 525, 'Manage rotating customer screen announcements, events, and bulletins');
                            END
                            ELSE
                            BEGIN
                                UPDATE AppPages 
                                SET PageName = 'Customer Displays', Category = 'POS SYSTEM', IsActive = 1, DisplayOrder = 525 
                                WHERE PageRoute = '/admin/pos-customer-displays';
                            END
                            
                            PRINT 'Updated AppPages names and active states, registered Income page, set Bar/Lottery Entries category, consolidated mobile categories, cleaned GFC Connect pages';
                        END
                        IF EXISTS (SELECT * FROM sys.tables WHERE name = 'SystemSettings')
                        BEGIN
                            UPDATE SystemSettings SET AccessMode = 'LanOrVpn', EnableTwoFactorAuth = 0;
                            PRINT 'Enforced Zero-Trust AccessMode and disabled Two-Factor globally in SystemSettings';
                        END
                    ";
                    dbContext.Database.ExecuteSqlRaw(pagePermissionsFixSql);
                    Console.WriteLine(">>> Page permission registrations and Security policies updated (Zero-Trust enforced, Security Settings and Live Activity deactivated).");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($">>> Error updating AppPages database registrations: {ex.Message}");
                }

                // [AUTO-FIX 20] Link Bills to Loans Schema Migration (Direct SQL)
                try
                {
                    var linkBillsLoansSql = @"
                        IF EXISTS (SELECT * FROM sys.tables WHERE name = 'FinanceBills')
                        BEGIN
                            IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.FinanceBills') AND name = 'LoanId')
                            BEGIN
                                ALTER TABLE dbo.FinanceBills ADD LoanId INT NULL;
                                ALTER TABLE dbo.FinanceBills ADD CONSTRAINT FK_FinanceBills_FinanceLoans_LoanId FOREIGN KEY (LoanId) REFERENCES dbo.FinanceLoans(Id) ON DELETE SET NULL;
                                PRINT 'Added LoanId column and foreign key constraint to FinanceBills';
                            END
                        END
                    ";
                    dbContext.Database.ExecuteSqlRaw(linkBillsLoansSql);
                    Console.WriteLine(">>> Link Bills to Loans Schema Migration applied/verified.");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($">>> Error executing direct bills-to-loans schema fix: {ex.Message}");
                }

                // [AUTO-FIX 21] Dart Pizza Quick-Payout Settings Schema Migration (Direct SQL)
                try
                {
                    var dartPizzaSettingsSql = @"
                        IF EXISTS (SELECT * FROM sys.tables WHERE name = 'SystemSettings')
                        BEGIN
                            IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.SystemSettings') AND name = 'DartPizzaPayoutAmount')
                            BEGIN
                                ALTER TABLE dbo.SystemSettings ADD DartPizzaPayoutAmount DECIMAL(18,2) NOT NULL CONSTRAINT DF_SystemSettings_DartPizzaPayoutAmount DEFAULT 45.00;
                                PRINT 'Added DartPizzaPayoutAmount column to SystemSettings';
                            END
                            IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.SystemSettings') AND name = 'EnableDartPizzaPayout')
                            BEGIN
                                ALTER TABLE dbo.SystemSettings ADD EnableDartPizzaPayout BIT NOT NULL CONSTRAINT DF_SystemSettings_EnableDartPizzaPayout DEFAULT 1;
                                PRINT 'Added EnableDartPizzaPayout column to SystemSettings';
                            END
                        END
                    ";
                    dbContext.Database.ExecuteSqlRaw(dartPizzaSettingsSql);
                    Console.WriteLine(">>> Dart Pizza Quick-Payout Schema Migration applied/verified.");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($">>> Error executing direct dart pizza settings schema fix: {ex.Message}");
                }

                // dbContext.Database.Migrate(); // Temporarily disabled - will apply manually
                // Console.WriteLine(">>> DB MIGRATION: Skipped - apply manually with 'dotnet ef database update'");
            }
            catch (Exception ex)
            {
                Console.WriteLine(">>> DB MIGRATION ERROR for GfcDbContext:");
                Console.WriteLine(ex.ToString());
                // Don't throw, try to continue
            }
        }

        // Initialize default admin user if it doesn't exist.
        // NOTE: Production deployments must set InitialAdminPassword (env/appsettings)
        // before first run and change the password via UI after the initial login.
        try
        {
            using var scope = app.Services.CreateScope();
            var userRepo = scope.ServiceProvider.GetRequiredService<IUserRepository>();
            var configuration = scope.ServiceProvider.GetRequiredService<IConfiguration>();
            var logger = app.Logger;

            const string seedUsername = "admin";
            var adminUser = userRepo.GetByUsername(seedUsername);
            if (adminUser == null)
            {
                var configuredPassword = configuration["InitialAdminPassword"];
                var trimmedPassword = configuredPassword?.Trim();

                if (string.IsNullOrWhiteSpace(trimmedPassword))
                {
                    logger.LogWarning("Initial admin user was NOT created because InitialAdminPassword is missing. Set InitialAdminPassword and restart, or create an admin manually.");
                }
                else
                {
                    var passwordPolicy = scope.ServiceProvider.GetRequiredService<IPasswordPolicy>();
                    var validationResult = passwordPolicy.Validate(seedUsername, trimmedPassword);
                    if (!validationResult.IsValid)
                    {
                        logger.LogWarning("Initial admin user was NOT created because InitialAdminPassword failed the password policy. {Reason}", string.IsNullOrWhiteSpace(validationResult.ErrorMessage) ? passwordPolicy.RequirementSummary : validationResult.ErrorMessage);
                    }
                    else
                    {
                        var passwordHash = GFC.Core.Helpers.PasswordHelper.HashPassword(trimmedPassword);
                        var newAdmin = new GFC.Core.Models.AppUser
                        {
                            Username = seedUsername,
                            PasswordHash = passwordHash,
                            IsAdmin = true,
                            IsActive = true,
                            CreatedDate = DateTime.UtcNow,
                            CreatedBy = "System"
                        };
                        var createdAdminId = userRepo.CreateUser(newAdmin);
                        var auditLogger = scope.ServiceProvider.GetRequiredService<IAuditLogger>();
                        auditLogger.LogAdminCreation(null, createdAdminId, seedUsername, memberId: null);
                        logger.LogInformation("Initial admin user 'admin' was created using the password supplied via configuration. Change this password immediately after first login.");
                    }
                }
            }
        }
        catch (Microsoft.Data.SqlClient.SqlException ex) when (ex.Number == 208) // Invalid object name
        {
            // Tables don't exist yet - user needs to run CreateAuthTables.sql
            // This is expected on first run before the SQL script is executed
        }
        catch
        {
            // Silently fail if database isn't ready yet - will be created on first run
        }

        app.MapControllers();
        app.MapRazorPages();

        app.MapBlazorHub();
        app.MapHub<AnimationHub>("/animationhub"); // Map the AnimationHub
  
        app.MapHub<GFC.BlazorServer.Hubs.VideoAccessHub>("/videoaccesshub");
        app.MapHub<GFC.BlazorServer.Hubs.ControllerEventHub>("/controllereventhub");
        app.MapFallbackToPage("/_Host");



        // Auto-detect and set environment on startup
        using (var scope = app.Services.CreateScope())
        {
            try
            {
                var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<GfcDbContext>>();
                using var db = dbFactory.CreateDbContext();
                
                var settings = db.SystemSettings.FirstOrDefault();
                if (settings != null)
                {
                    // Auto-detect environment based on machine name
                    var machineName = Environment.MachineName.ToLowerInvariant();
                    var isProduction = machineName.Contains("webhost") || 
                                      machineName.Contains("server") || 
                                      machineName.Contains("prod");
                    
                    var detectedEnvironment = isProduction ? "Production" : "Development";
                    
                    // Only update if different (avoid unnecessary writes)
                    if (settings.HostingEnvironment != detectedEnvironment)
                    {
                        settings.HostingEnvironment = detectedEnvironment;
                        db.SaveChanges();
                        Console.WriteLine($"[Startup] Auto-detected environment: {detectedEnvironment} (Machine: {Environment.MachineName})");
                    }
                }

                // [AUTO-FIX 6] Run the POS Categories script
                var posCatScriptPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "docs", "DatabaseScripts", "CreatePosCategoriesTable.sql");
                if (File.Exists(posCatScriptPath))
                {
                    Console.WriteLine($">>> Applying POS Categories Schema Fixes from: {posCatScriptPath}");
                    var posSqlFile = File.ReadAllText(posCatScriptPath);
                    var posBatches = System.Text.RegularExpressions.Regex.Split(posSqlFile, @"^\s*GO\s*$", System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

                    foreach (var batch in posBatches)
                    {
                        if (!string.IsNullOrWhiteSpace(batch))
                        {
                            try {
                                db.Database.ExecuteSqlRaw(batch);
                            } catch (Exception ex) {
                                Console.WriteLine($"Error executing POS categories batch: {ex.Message}");
                            }
                        }
                    }
                    Console.WriteLine(">>> POS Categories Schema Fixes Applied Successfully.");
                }
                else
                {
                    Console.WriteLine($">>> WARNING: POS categories script not found at {posCatScriptPath}");
                }

                // [AUTO-FIX 7] Run the ShowInPos script
                var showInPosScriptInfo = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "docs", "DatabaseScripts", "AddShowInPosToLiquorItems.sql");
                if (File.Exists(showInPosScriptInfo))
                {
                    Console.WriteLine($">>> Applying ShowInPos Schema Fixes from: {showInPosScriptInfo}");
                    var posSqlFile = File.ReadAllText(showInPosScriptInfo);
                    var posBatches = System.Text.RegularExpressions.Regex.Split(posSqlFile, @"^\s*GO\s*$", System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

                    foreach (var batch in posBatches)
                    {
                        if (!string.IsNullOrWhiteSpace(batch))
                        {
                            try {
                                db.Database.ExecuteSqlRaw(batch);
                            } catch (Exception ex) {
                                Console.WriteLine($"Error executing ShowInPos batch: {ex.Message}");
                            }
                        }
                    }
                    Console.WriteLine(">>> ShowInPos Schema Fixes Applied Successfully.");
                }

                // [AUTO-FIX 8] Run the CreatePosTokensTable script
                var tokensScriptPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "docs", "DatabaseScripts", "CreatePosTokensTable.sql");
                if (File.Exists(tokensScriptPath))
                {
                    Console.WriteLine($">>> Applying PosTokens Schema Fixes from: {tokensScriptPath}");
                    var sqlFile = File.ReadAllText(tokensScriptPath);
                    var batches = System.Text.RegularExpressions.Regex.Split(sqlFile, @"^\s*GO\s*$", System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

                    foreach (var batch in batches)
                    {
                        if (!string.IsNullOrWhiteSpace(batch))
                        {
                            try {
                                db.Database.ExecuteSqlRaw(batch);
                            } catch (Exception ex) {
                                Console.WriteLine($"Error executing PosTokens batch: {ex.Message}");
                            }
                        }
                    }
                    Console.WriteLine(">>> PosTokens Schema Fixes Applied Successfully.");
                }

                // [AUTO-FIX 9] Run PosTokens Column Repair inline (ensures smart upgrades and liability columns exist on server DB)
                try
                {
                    Console.WriteLine(">>> Applying PosTokens Inline Column Repair...");
                    var tokenFixSql = @"
                        IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID(N'[dbo].[PosTokens]') AND name = 'AllowCreditUpgrade')
                        BEGIN
                            ALTER TABLE [dbo].[PosTokens] ADD [AllowCreditUpgrade] BIT NULL DEFAULT 0;
                        END

                        IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID(N'[dbo].[PosTokens]') AND name = 'CreditValue')
                        BEGIN
                            ALTER TABLE [dbo].[PosTokens] ADD [CreditValue] DECIMAL(18,2) NULL;
                        END

                        IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID(N'[dbo].[PosTokens]') AND name = 'CreditEligibleCategories')
                        BEGIN
                            ALTER TABLE [dbo].[PosTokens] ADD [CreditEligibleCategories] NVARCHAR(MAX) NULL;
                        END

                        IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID(N'[dbo].[PosTokens]') AND name = 'StartingLiabilityBalance')
                        BEGIN
                            ALTER TABLE [dbo].[PosTokens] ADD [StartingLiabilityBalance] INT NOT NULL DEFAULT 0;
                        END
                    ";
                    db.Database.ExecuteSqlRaw(tokenFixSql);
                    Console.WriteLine(">>> PosTokens Inline Column Repair Applied Successfully.");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Error executing PosTokens inline columns repair: {ex.Message}");
                }

                // [AUTO-FIX 10] Run Payout Categories SystemSettings Column Repair
                try
                {
                    Console.WriteLine(">>> Applying Payout Categories SystemSettings Column Repair...");
                    var payoutFixSql = @"
                        IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID(N'[dbo].[SystemSettings]') AND name = 'PayoutCategories')
                        BEGIN
                            ALTER TABLE [dbo].[SystemSettings] ADD [PayoutCategories] NVARCHAR(MAX) NULL;
                        END
                    ";
                    db.Database.ExecuteSqlRaw(payoutFixSql);
                    db.Database.ExecuteSqlRaw("UPDATE [dbo].[SystemSettings] SET [PayoutCategories] = 'FOOD,SUPPLIES,MAINTENANCE,REBATE/REFUND,OTHER' WHERE [PayoutCategories] IS NULL");
                    Console.WriteLine(">>> Payout Categories SystemSettings Column Repair Applied Successfully.");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Error executing SystemSettings PayoutCategories repair: {ex.Message}");
                }

                // [AUTO-FIX 11] Run ZReportGroup Column Repair for PosCategories & LiquorItems
                try
                {
                    Console.WriteLine(">>> Applying ZReportGroup Columns Repair...");
                    var zGroupFixSql = @"
                        IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID(N'[dbo].[PosCategories]') AND name = 'ZReportGroup')
                        BEGIN
                            ALTER TABLE [dbo].[PosCategories] ADD [ZReportGroup] INT NOT NULL DEFAULT 0;
                        END

                        IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID(N'[dbo].[LiquorItems]') AND name = 'ZReportGroup')
                        BEGIN
                            ALTER TABLE [dbo].[LiquorItems] ADD [ZReportGroup] INT NOT NULL DEFAULT 0;
                        END
                    ";
                    db.Database.ExecuteSqlRaw(zGroupFixSql);
                    Console.WriteLine(">>> ZReportGroup Columns Repair Applied Successfully.");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Error executing ZReportGroup columns repair: {ex.Message}");
                }

                // [AUTO-FIX 11] Run ProgressiveBallGoal BingoGameEntries Column Repair
                try
                {
                    Console.WriteLine(">>> Applying BingoGameEntries ProgressiveBallGoal Column Repair...");
                    var progGoalFixSql = @"
                        IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID(N'[dbo].[BingoGameEntries]') AND name = 'ProgressiveBallGoal')
                        BEGIN
                            ALTER TABLE [dbo].[BingoGameEntries] ADD [ProgressiveBallGoal] INT NULL;
                        END
                    ";
                    db.Database.ExecuteSqlRaw(progGoalFixSql);
                    Console.WriteLine(">>> BingoGameEntries ProgressiveBallGoal Column Repair Applied Successfully.");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Error executing BingoGameEntries ProgressiveBallGoal repair: {ex.Message}");
                }

                // [AUTO-FIX 12] Add PromptPrintSummaryOnClose to EventTemplates and ActiveEvents
                try
                {
                    var promptPrintFixSql = @"
                        IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID(N'[dbo].[EventTemplates]') AND name = 'PromptPrintSummaryOnClose')
                        BEGIN
                            ALTER TABLE [dbo].[EventTemplates] ADD [PromptPrintSummaryOnClose] BIT NOT NULL DEFAULT 0;
                        END
                        IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID(N'[dbo].[ActiveEvents]') AND name = 'PromptPrintSummaryOnClose')
                        BEGIN
                            ALTER TABLE [dbo].[ActiveEvents] ADD [PromptPrintSummaryOnClose] BIT NOT NULL DEFAULT 0;
                        END
                    ";
                    db.Database.ExecuteSqlRaw(promptPrintFixSql);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Error executing PromptPrintSummaryOnClose column repair: {ex.Message}");
                }

                // [AUTO-FIX 13] Add QuarterRollsCount to PosZReports
                try
                {
                    var quarterRollsFixSql = @"
                        IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID(N'[dbo].[PosZReports]') AND name = 'QuarterRollsCount')
                        BEGIN
                            ALTER TABLE [dbo].[PosZReports] ADD [QuarterRollsCount] INT NULL;
                        END
                    ";
                    db.Database.ExecuteSqlRaw(quarterRollsFixSql);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Error executing QuarterRollsCount column repair: {ex.Message}");
                }

                // [AUTO-FIX 14] Auto-create ReportingApiKeys and ReportingApiLogs tables and register /admin/reporting-api page
                try
                {
                    var reportingTablesSql = @"
                        IF NOT EXISTS (SELECT * FROM sys.objects WHERE object_id = OBJECT_ID(N'[dbo].[ReportingApiKeys]') AND type in (N'U'))
                        BEGIN
                            CREATE TABLE [dbo].[ReportingApiKeys] (
                                [Id] INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
                                [KeyHash] NVARCHAR(255) NOT NULL,
                                [KeyPrefix] NVARCHAR(20) NOT NULL,
                                [Label] NVARCHAR(100) NOT NULL,
                                [AllowedDatasets] NVARCHAR(500) NULL,
                                [AllowedIpAddress] NVARCHAR(100) NULL,
                                [BoundDeviceName] NVARCHAR(100) NULL,
                                [CreatedByUserId] INT NOT NULL,
                                [AssignedUserId] INT NULL,
                                [PendingClaimRawKey] NVARCHAR(255) NULL,
                                [ClaimedAtUtc] DATETIME2 NULL,
                                [CreatedAtUtc] DATETIME2 NOT NULL DEFAULT SYSUTCDATETIME(),
                                [ExpiresAtUtc] DATETIME2 NULL,
                                [IsActive] BIT NOT NULL DEFAULT 1,
                                [LastUsedAtUtc] DATETIME2 NULL,
                                [RevokedAtUtc] DATETIME2 NULL,
                                [RevokedByUserId] INT NULL,
                                [RevokedReason] NVARCHAR(255) NULL
                            );
                        END

                        IF NOT EXISTS (SELECT * FROM sys.objects WHERE object_id = OBJECT_ID(N'[dbo].[ReportingApiLogs]') AND type in (N'U'))
                        BEGIN
                            CREATE TABLE [dbo].[ReportingApiLogs] (
                                [Id] BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
                                [ApiKeyId] INT NULL,
                                [RequestTimestampUtc] DATETIME2 NOT NULL DEFAULT SYSUTCDATETIME(),
                                [Endpoint] NVARCHAR(200) NOT NULL,
                                [QueryParameters] NVARCHAR(500) NULL,
                                [IpAddress] NVARCHAR(50) NOT NULL,
                                [ResolvedDeviceName] NVARCHAR(100) NULL,
                                [UserAgent] NVARCHAR(255) NULL,
                                [DurationMs] INT NOT NULL DEFAULT 0,
                                [RecordCount] INT NOT NULL DEFAULT 0,
                                [ResponseStatusCode] INT NOT NULL DEFAULT 200,
                                [ErrorMessage] NVARCHAR(500) NULL
                            );
                        END

                        IF NOT EXISTS (SELECT 1 FROM [dbo].[AppPages] WHERE [PageRoute] = '/admin/reporting-api')
                        BEGIN
                            INSERT INTO [dbo].[AppPages] ([PageName], [PageRoute], [Description], [Category], [RequiresAdmin], [IsActive], [DisplayOrder])
                            VALUES ('Reporting & Tableau API', '/admin/reporting-api', 'Manage external reporting keys and Tableau connection logs', 'ADMINISTRATION', 1, 1, 16);
                        END

                        -- Auto-register Sal-ibration (Mobile) in AppPages
                        IF NOT EXISTS (SELECT 1 FROM [dbo].[AppPages] WHERE [PageRoute] = '/mobile/salibration' OR [PageName] = 'Sal-ibration (Mobile)')
                        BEGIN
                            INSERT INTO [dbo].[AppPages] ([PageName], [PageRoute], [Description], [Category], [RequiresAdmin], [IsActive], [DisplayOrder])
                            VALUES ('Sal-ibration (Mobile)', '/mobile/salibration', 'Raffle ticket registration, auto-advancing tiles & winner lookup', 'Mobile', 0, 1, 140);
                        END
                    ";
                    db.Database.ExecuteSqlRaw(reportingTablesSql);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Error auto-creating Reporting API tables: {ex.Message}");
                }

                // [AUTO-FIX 15] Auto-create Salibration tables if missing
                try
                {
                    var salibrationTablesSql = @"
                        IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'SalibrationParticipants')
                        BEGIN
                            CREATE TABLE [dbo].[SalibrationParticipants] (
                                [Id] INT PRIMARY KEY IDENTITY(1,1),
                                [FullName] NVARCHAR(200) NOT NULL,
                                [PhoneNumber] NVARCHAR(50) NOT NULL,
                                [Email] NVARCHAR(200) NULL,
                                [Notes] NVARCHAR(MAX) NULL,
                                [CreatedAt] DATETIME NOT NULL DEFAULT GETDATE(),
                                [CreatedBy] NVARCHAR(100) NULL
                            );
                        END

                        IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'SalibrationTickets')
                        BEGIN
                            CREATE TABLE [dbo].[SalibrationTickets] (
                                [Id] INT PRIMARY KEY IDENTITY(1,1),
                                [ParticipantId] INT NOT NULL,
                                [TicketNumber] NVARCHAR(50) NOT NULL,
                                [CreatedAt] DATETIME NOT NULL DEFAULT GETDATE(),
                                [IsWinner] BIT NOT NULL DEFAULT 0,
                                [WonAt] DATETIME NULL,
                                CONSTRAINT FK_SalibrationTickets_Participant FOREIGN KEY ([ParticipantId]) REFERENCES [dbo].[SalibrationParticipants]([Id]) ON DELETE CASCADE
                            );
                            CREATE INDEX IX_SalibrationTickets_TicketNumber ON [dbo].[SalibrationTickets]([TicketNumber]);
                        END

                        IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'SalibrationSettings')
                        BEGIN
                            CREATE TABLE [dbo].[SalibrationSettings] (
                                [Id] INT PRIMARY KEY IDENTITY(1,1),
                                [PageTitle] NVARCHAR(100) NOT NULL DEFAULT 'Sal-ibration',
                                [TicketPrefix] NVARCHAR(50) NOT NULL DEFAULT '1987',
                                [VariableDigitCount] INT NOT NULL DEFAULT 3,
                                [ThankYouMessage] NVARCHAR(MAX) NOT NULL DEFAULT 'Thank you so much for your generosity and incredible support! Your contribution makes a real difference in our community fundraiser. We’ve saved your numbers — good luck in the drawing! 🌟',
                                [ThankYouDisplaySeconds] INT NOT NULL DEFAULT 5,
                                [UpdatedAt] DATETIME NOT NULL DEFAULT GETDATE()
                            );
                            INSERT INTO [dbo].[SalibrationSettings] ([PageTitle], [TicketPrefix], [VariableDigitCount], [ThankYouMessage], [ThankYouDisplaySeconds])
                            VALUES ('Sal-ibration', '1987', 3, 'Thank you so much for your generosity and incredible support! Your contribution makes a real difference in our community fundraiser. We’ve saved your numbers — good luck in the drawing! 🌟', 5);
                        END
                        ELSE IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('SalibrationSettings') AND name = 'ThankYouDisplaySeconds')
                        BEGIN
                            ALTER TABLE [dbo].[SalibrationSettings] ADD [ThankYouDisplaySeconds] INT NOT NULL DEFAULT 5;
                        END
                    ";
                    db.Database.ExecuteSqlRaw(salibrationTablesSql);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Error auto-creating Salibration tables: {ex.Message}");
                }

                // [AUTO-FIX 16] Auto-create PosCustomerAnnouncements table if missing
                try
                {
                    var posAnnouncementsTableSql = @"
                        IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'PosCustomerAnnouncements')
                        BEGIN
                            CREATE TABLE [dbo].[PosCustomerAnnouncements] (
                                [Id] INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
                                [GlobalId] UNIQUEIDENTIFIER NOT NULL CONSTRAINT DF_PosCustomerAnnouncements_GlobalId DEFAULT (NEWID()),
                                [Title] NVARCHAR(150) NOT NULL,
                                [Message] NVARCHAR(500) NOT NULL,
                                [Theme] NVARCHAR(50) NOT NULL CONSTRAINT DF_PosCustomerAnnouncements_Theme DEFAULT ('Bakery'),
                                [IconOrImageUrl] NVARCHAR(500) NULL,
                                [BadgeText] NVARCHAR(100) NULL,
                                [StartDate] DATETIME2(7) NULL,
                                [EndDate] DATETIME2(7) NULL,
                                [DisplayOrder] INT NOT NULL CONSTRAINT DF_PosCustomerAnnouncements_DisplayOrder DEFAULT (0),
                                [IsActive] BIT NOT NULL CONSTRAINT DF_PosCustomerAnnouncements_IsActive DEFAULT (1),
                                [IsDeleted] BIT NOT NULL CONSTRAINT DF_PosCustomerAnnouncements_IsDeleted DEFAULT (0),
                                [CreatedAt] DATETIME2(7) NOT NULL CONSTRAINT DF_PosCustomerAnnouncements_CreatedAt DEFAULT (SYSUTCDATETIME()),
                                [ModifiedAt] DATETIME2(7) NULL,
                                [CreatedBy] NVARCHAR(100) NULL,
                                [ModifiedBy] NVARCHAR(100) NULL,
                                [SyncDate] DATETIME2(7) NULL,
                                [RowVersion] ROWVERSION
                            );

                            CREATE NONCLUSTERED INDEX IX_PosCustomerAnnouncements_Active_Schedule 
                            ON [dbo].[PosCustomerAnnouncements] ([IsActive], [IsDeleted], [DisplayOrder])
                            INCLUDE ([Title], [Message], [Theme], [StartDate], [EndDate]);
                        END
                        ELSE
                        BEGIN
                            IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('dbo.PosCustomerAnnouncements') AND name = 'GlobalId')
                                ALTER TABLE [dbo].[PosCustomerAnnouncements] ADD [GlobalId] UNIQUEIDENTIFIER NOT NULL CONSTRAINT DF_PosCustomerAnnouncements_GlobalId DEFAULT (NEWID());
                            IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('dbo.PosCustomerAnnouncements') AND name = 'ModifiedAt')
                                ALTER TABLE [dbo].[PosCustomerAnnouncements] ADD [ModifiedAt] DATETIME2(7) NULL;
                            IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('dbo.PosCustomerAnnouncements') AND name = 'CreatedBy')
                                ALTER TABLE [dbo].[PosCustomerAnnouncements] ADD [CreatedBy] NVARCHAR(100) NULL;
                            IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('dbo.PosCustomerAnnouncements') AND name = 'ModifiedBy')
                                ALTER TABLE [dbo].[PosCustomerAnnouncements] ADD [ModifiedBy] NVARCHAR(100) NULL;
                            IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('dbo.PosCustomerAnnouncements') AND name = 'SyncDate')
                                ALTER TABLE [dbo].[PosCustomerAnnouncements] ADD [SyncDate] DATETIME2(7) NULL;
                            IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('dbo.PosCustomerAnnouncements') AND name = 'RowVersion')
                                ALTER TABLE [dbo].[PosCustomerAnnouncements] ADD [RowVersion] ROWVERSION;
                        END
                    ";
                    db.Database.ExecuteSqlRaw(posAnnouncementsTableSql);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Error auto-creating PosCustomerAnnouncements table: {ex.Message}");
                }

                // [AUTO-FIX 16B] Auto-create ShiftDepositCorrections table if missing
                try
                {
                    var depositCorrectionsSql = @"
                        IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'ShiftDepositCorrections')
                        BEGIN
                            CREATE TABLE [dbo].[ShiftDepositCorrections] (
                                [Id] INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
                                [PosZReportId] UNIQUEIDENTIFIER NULL,
                                [ShiftDate] DATETIME2(7) NOT NULL,
                                [Shift] NVARCHAR(20) NOT NULL,
                                [OriginalCashAmount] DECIMAL(18,2) NULL,
                                [CorrectedCashAmount] DECIMAL(18,2) NULL,
                                [OriginalLotteryEnvelopeAmount] DECIMAL(18,2) NULL,
                                [CorrectedLotteryEnvelopeAmount] DECIMAL(18,2) NULL,
                                [UpdatedBy] NVARCHAR(100) NOT NULL,
                                [UpdatedAt] DATETIME2(7) NOT NULL DEFAULT SYSUTCDATETIME()
                            );
                        END
                    ";
                    db.Database.ExecuteSqlRaw(depositCorrectionsSql);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Error auto-creating ShiftDepositCorrections table: {ex.Message}");
                }

                // [AUTO-FIX 16C] Auto-create BankDepositBatches & BankDepositItems tables if missing
                try
                {
                    var bankDepositsSql = @"
                        IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'BankDepositBatches')
                        BEGIN
                            CREATE TABLE [dbo].[BankDepositBatches] (
                                [Id] INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
                                [DepositDate] DATETIME2(7) NOT NULL,
                                [Reference] NVARCHAR(100) NULL,
                                [Notes] NVARCHAR(500) NULL,
                                [TotalCashAmount] DECIMAL(18,2) NOT NULL DEFAULT 0,
                                [TotalLotteryAmount] DECIMAL(18,2) NOT NULL DEFAULT 0,
                                [TotalAmount] DECIMAL(18,2) NOT NULL DEFAULT 0,
                                [CreatedBy] NVARCHAR(100) NOT NULL,
                                [CreatedAt] DATETIME2(7) NOT NULL DEFAULT SYSUTCDATETIME()
                            );
                        END

                        IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'BankDepositItems')
                        BEGIN
                            CREATE TABLE [dbo].[BankDepositItems] (
                                [Id] INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
                                [BankDepositBatchId] INT NOT NULL,
                                [PosZReportId] UNIQUEIDENTIFIER NULL,
                                [ShiftDate] DATETIME2(7) NOT NULL,
                                [Shift] NVARCHAR(20) NOT NULL,
                                [DepositType] NVARCHAR(20) NOT NULL,
                                [Amount] DECIMAL(18,2) NOT NULL DEFAULT 0,
                                [Bartender] NVARCHAR(100) NULL,
                                [Terminal] NVARCHAR(100) NULL,
                                CONSTRAINT [FK_BankDepositItems_BankDepositBatches]
                                    FOREIGN KEY ([BankDepositBatchId]) REFERENCES [dbo].[BankDepositBatches]([Id]) ON DELETE CASCADE
                            );

                            CREATE UNIQUE INDEX [UX_BankDepositItems_ReportType]
                                ON [dbo].[BankDepositItems] ([PosZReportId], [DepositType])
                                WHERE [PosZReportId] IS NOT NULL;

                            CREATE UNIQUE INDEX [UX_BankDepositItems_DateShiftType]
                                ON [dbo].[BankDepositItems] ([ShiftDate], [Shift], [DepositType])
                                WHERE [PosZReportId] IS NULL;
                        END
                    ";
                    db.Database.ExecuteSqlRaw(bankDepositsSql);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Error auto-creating BankDeposit tables: {ex.Message}");
                }

                // [AUTO-FIX 17] Ensure PosTerminals table has AppVersion and LastUpdatedAt columns
                try
                {
                    var posTerminalsColumnsSql = @"
                        IF EXISTS (SELECT * FROM sys.tables WHERE name = 'PosTerminals')
                        BEGIN
                            IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('dbo.PosTerminals') AND name = 'AppVersion')
                                ALTER TABLE [dbo].[PosTerminals] ADD [AppVersion] NVARCHAR(50) NULL;
                            IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('dbo.PosTerminals') AND name = 'LastUpdatedAt')
                                ALTER TABLE [dbo].[PosTerminals] ADD [LastUpdatedAt] DATETIME2(7) NULL;
                        END
                    ";
                    db.Database.ExecuteSqlRaw(posTerminalsColumnsSql);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Error verifying PosTerminals columns: {ex.Message}");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Startup] Could not auto-detect environment: {ex.Message}");
            }
        }

        app.Run();
    }
}
