using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SolarPaygo.Api.Data;
using SolarPaygo.Api.Models;
using SolarPaygo.Api.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Security.Claims;
using System.IdentityModel.Tokens.Jwt;

namespace SolarPaygo.Api.Controllers
{
    [Authorize]
    [Route("api/[controller]")]
    [ApiController]
    public class DashboardController : ControllerBase
    {
        private readonly SolarDbContext _context;
        private readonly ISquadService _squadService;
        private readonly IStronVendingService _vendingService;
        private readonly ILogger<DashboardController> _logger;
        private readonly IConfiguration _configuration;

        public DashboardController(
            SolarDbContext context, 
            ISquadService squadService, 
            IStronVendingService vendingService,
            ILogger<DashboardController> logger,
            IConfiguration configuration)
        {
            _context = context;
            _squadService = squadService;
            _vendingService = vendingService;
            _logger = logger;
            _configuration = configuration;
        }

        // 1. Fetch Systems (fast DB query)
        [Authorize(Roles = "Admin")]
        [HttpGet("systems")]
        public async Task<IActionResult> GetDashboardSummary()
        {
            var systems = await _context.SolarSystems.Where(s => s.DeletedAt == null).Include(s => s.PricePlan).Include(s => s.DeviceGroup).ToListAsync();

            // Calculate today's revenue
            var today = DateTime.UtcNow.Date;
            var revenueToday = await _context.Transactions
                .Where(t => t.Status == "Completed" && t.TransactionDate >= today)
                .SumAsync(t => t.AmountPaid);
                
            // Get recent payments
            var recentPayments = await _context.Transactions
                .Include(t => t.SolarSystem)
                .Where(t => t.Status == "Completed")
                .OrderByDescending(t => t.TransactionDate)
                .Take(10)
                .Select(t => new {
                    t.Id,
                    HardwareId = t.SolarSystem!.HardwareId,
                    StronMeterId = t.SolarSystem!.StronMeterId,
                    t.AmountPaid,
                    t.UnitsAdded,
                    t.StsToken,
                    t.TransactionDate
                })
                .ToListAsync();

            // Build enriched system list with cached meter connectivity flag
            // A meter is considered "Online" if its last sync time was within the last 15 minutes
            var enrichedSystems = systems.Select(s => new {
                s.Id, s.HardwareId, s.Status, s.AvailableUnits, s.OwnerName, s.StronMeterId,
                s.VirtualAccountNumber, s.VirtualBankName, s.CustomerEmail, s.CustomerPhone,
                s.CustomerBvn, s.CustomerDob, s.CustomerGender,
                s.PrepaidNairaBalance, s.PendingWalletBalance, s.CumulativeKwhConsumed, s.CumulativeKwhBought,
                s.LastSyncTime, s.LastSyncKwh, s.MaxLoadWatts,
                s.DailyKwhConsumed, s.DailyTimeActiveHours, s.DailyAmountCharged,
                s.Voltage, s.Current, s.Power, s.RelayState, s.CoverState, s.IsOverloaded,
                s.GeneratorCapacity,
                s.AgreementMonths, s.AgreementStartDate, s.PricePlanId,
                s.IsLoanFinanced, s.TotalProductCost, s.LoanedCapital, s.MonthlyLoanInterestPercent,
                s.AutoRelayCutOnUnmetQuota, s.AccumulatedDailyPenalty, s.DailyPenaltyPercent, s.LastPenaltyAccrualDate, s.IsRepossessionFlagged,
                PricePlan = s.PricePlan == null ? null : new {
                    s.PricePlan.Id, s.PricePlan.Band, s.PricePlan.Name, s.PricePlan.PricePerKwh,
                    s.PricePlan.LoyaltyDiscountEnabled, s.PricePlan.LoyaltyThresholdKwh, s.PricePlan.LoyaltyDiscountPercent,
                    s.PricePlan.TimeFloorProtectionEnabled, s.PricePlan.TimeFloorRatePerHour, s.PricePlan.TimeFloorMinimumKwh
                },
                s.DeviceGroupId,
                DeviceGroup = s.DeviceGroup == null ? null : new {
                    s.DeviceGroup.Id, s.DeviceGroup.Name, s.DeviceGroup.Description, s.DeviceGroup.DisplayOrder, s.DeviceGroup.IsActive
                },
                MeterOnline = s.LastSyncTime.HasValue && (DateTime.UtcNow - s.LastSyncTime.Value).TotalMinutes < 15
            }).ToList();

            return Ok(new {
                Systems = enrichedSystems,
                RevenueToday = revenueToday,
                RecentPayments = recentPayments
            });
        }

        // Helper: Syncs live Stron telemetry, applies overload cutoff, and calculates daily hybrid billing
        // Returns true if the meter responded (online), false if offline/unreachable
        private async Task<bool> SyncSystemAndApplyBilling(SolarSystem sys)
        {
            if (string.IsNullOrWhiteSpace(sys.StronMeterId)) return false;

            // 1. Call Stron live API to get the current meter status
            var status = await _vendingService.QueryMeterStatusAsync(sys.StronMeterId, DateTime.UtcNow);
            if (status == null) return false; // Meter offline — skip sync, return offline

            // Offline Recharge Auto-Delivery: Deliver any pending offline tokens now that meter is online
            var undeliveredTokens = await _context.Transactions
                .Where(t => t.SolarSystemId == sys.Id && !t.IsDeliveredToMeter && !string.IsNullOrEmpty(t.StsToken))
                .OrderBy(t => t.TransactionDate)
                .ToListAsync();

            if (undeliveredTokens.Count > 0)
            {
                _logger.LogInformation("[SyncSystemAndApplyBilling] Meter {MeterId} is online! Delivering {Count} pending offline tokens...", sys.StronMeterId, undeliveredTokens.Count);
                bool anyDelivered = false;
                foreach (var pendingTx in undeliveredTokens)
                {
                    bool sent = await _vendingService.SendTokenRemotelyAsync(sys.StronMeterId, pendingTx.StsToken!);
                    if (sent)
                    {
                        pendingTx.IsDeliveredToMeter = true;
                        anyDelivered = true;
                        _logger.LogInformation("[SyncSystemAndApplyBilling] Successfully delivered offline token {Token} to meter {MeterId}!", pendingTx.StsToken, sys.StronMeterId);
                    }
                    else
                    {
                        _logger.LogWarning("[SyncSystemAndApplyBilling] Could not deliver token {Token} to meter {MeterId}. Will retry.", pendingTx.StsToken, sys.StronMeterId);
                    }
                }

                if (anyDelivered)
                {
                    sys.Status = "Active";
                    sys.RelayState = "1";
                    await _vendingService.SetRemoteSwitchAsync(sys.StronMeterId, turnOn: true);

                    try
                    {
                        var refreshed = await _vendingService.QueryMeterStatusAsync(sys.StronMeterId, DateTime.UtcNow);
                        if (refreshed != null) status = refreshed;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "[SyncSystemAndApplyBilling] Error refreshing meter status after token delivery");
                    }
                }
            }

            // Update live telemetry data
            sys.Voltage = status.Voltage;
            sys.Current = status.Current;
            sys.Power = status.Power;
            sys.CoverState = status.CoverState;

            // Trust the meter's own reported remaining balance directly instead of computing it
            // locally — keeps the displayed "remaining kWh" in sync with the physical meter
            // (including immediately after a Clear Credit reset).
            sys.AvailableUnits = status.ResidualAmount;

            // Ensure MaxLoadWatts aligns with declared GeneratorCapacity (e.g., 2KV => 2000W)
            if (!string.IsNullOrWhiteSpace(sys.GeneratorCapacity))
            {
                sys.MaxLoadWatts = ResolveMaxLoadWatts(sys.GeneratorCapacity);
            }

            // 2. Enforce Maximum Load Limit
            if (sys.Power > sys.MaxLoadWatts && sys.Status != "Locked")
            {
                _logger.LogWarning("[Overload] System {Id} exceeded {Max}W. Current Power: {Power}W. Locking system.", sys.Id, sys.MaxLoadWatts, sys.Power);
                sys.Status = "Locked";
                sys.RelayState = "0";
                sys.IsOverloaded = true;
                await _vendingService.SetRemoteSwitchAsync(sys.StronMeterId, turnOn: false);
                return true; // Meter was reachable — relay cut due to overload
            }

            // 3. Perform Billing calculations if it has been synced before
            DateTime now = DateTime.UtcNow;
            if (sys.LastSyncTime.HasValue)
            {
                // Reset daily trackers if it is a new day
                var today = now.Date;
                if (sys.LastBillingDate != today)
                {
                    sys.LastBillingDate = today;
                    sys.DailyKwhConsumed = 0;
                    sys.DailyTimeActiveHours = 0;
                    sys.DailyAmountCharged = 0;
                }

                double hoursElapsed = (now - sys.LastSyncTime.Value).TotalHours;
                
                // Track kWh difference
                decimal kwhUsed = status.CumulativeConsumption - sys.LastSyncKwh;
                if (kwhUsed < 0) kwhUsed = 0; // Handle meter resets

                // Only process billing if they actually drew power (used units) or the relay is actively drawing current
                if (kwhUsed > 0 || sys.Power > 0)
                {
                    // Increment daily trackers
                    sys.DailyKwhConsumed += kwhUsed;
                    sys.DailyTimeActiveHours += (decimal)hoursElapsed;
                    sys.CumulativeKwhConsumed += kwhUsed;
                    // AvailableUnits is now set directly from status.ResidualAmount above.

                    // Rate/billing floor resolved via PricingEngine — uses the system's assigned
                    // price plan if any, otherwise falls back to legacy hardcoded pricing.
                    decimal rate = PricingEngine.ResolveRate(sys);
                    decimal targetDailyCharge = PricingEngine.ComputeTargetDailyCharge(sys, rate);

                    // Deduct the difference between what they SHOULD pay for today and what they ALREADY paid today
                    decimal amountToDeduct = targetDailyCharge - sys.DailyAmountCharged;

                    if (amountToDeduct > 0)
                    {
                        sys.PrepaidNairaBalance -= amountToDeduct;
                        if (sys.PrepaidNairaBalance < 0) sys.PrepaidNairaBalance = 0;
                        
                        sys.DailyAmountCharged += amountToDeduct; // Mark as charged for the day
                    }

                    // Enforce lock if balance/units are depleted (plain per-kWh plans require both <= 0)
                    bool timeFloorActive = sys.PricePlan?.TimeFloorProtectionEnabled ?? true;
                    bool shouldCutRelay = timeFloorActive
                        ? (sys.PrepaidNairaBalance <= 0 || sys.AvailableUnits <= 0)
                        : (sys.PrepaidNairaBalance <= 0 && sys.AvailableUnits <= 0);
                    if (shouldCutRelay)
                    {
                        if (sys.Status != "Locked")
                        {
                            sys.Status = "Locked";
                            sys.RelayState = "0"; // Relay off
                            await _vendingService.SetRemoteSwitchAsync(sys.StronMeterId, turnOn: false);
                        }
                    }
                }

                // Update sync markers
                sys.LastSyncTime = now;
                sys.LastSyncKwh = status.CumulativeConsumption;
            }
            else
            {
                // First sync initialization
                sys.LastSyncTime = now;
                sys.LastSyncKwh = status.CumulativeConsumption;
                sys.LastBillingDate = now.Date;
            }

            return true; // Meter was reachable
        }

        [Authorize(Roles = "Admin")]
        [HttpGet("systems/{id}")]
        public async Task<IActionResult> GetSystemDetails(int id, [FromQuery] bool sync = false)
        {
            var system = await _context.SolarSystems.Where(s => s.DeletedAt == null).Include(s => s.PricePlan).FirstOrDefaultAsync(s => s.Id == id);
            if (system == null) return NotFound();

            // Synchronous hardware IoT sync only if explicitly requested (e.g. ?sync=true)
            if (sync)
            {
                try
                {
                    await SyncSystemAndApplyBilling(system);
                    await _context.SaveChangesAsync();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[GetSystemDetails] Remote IoT sync failed for system {Id}", id);
                }
            }

            var logs = await _context.UsageLogs
                .Where(l => l.SolarSystemId == id)
                .OrderByDescending(l => l.Timestamp)
                .Take(20)
                .ToListAsync();

            var transactions = await _context.Transactions
                .Where(t => t.SolarSystemId == id)
                .OrderByDescending(t => t.TransactionDate)
                .ToListAsync();

            // Include computed MeterOnline flag (true if last sync within 15 minutes)
            bool meterOnline = system.LastSyncTime.HasValue && (DateTime.UtcNow - system.LastSyncTime.Value).TotalMinutes < 15;

            return Ok(new {
                System = new {
                    system.Id, system.HardwareId, system.Status, system.AvailableUnits, system.OwnerName,
                    system.StronMeterId, system.VirtualAccountNumber, system.VirtualBankName,
                    system.CustomerEmail, system.CustomerPhone, system.PrepaidNairaBalance,
                    system.PendingWalletBalance, system.CumulativeKwhConsumed, system.CumulativeKwhBought,
                    system.LastSyncTime, system.LastSyncKwh, system.MaxLoadWatts,
                    system.DailyKwhConsumed, system.DailyTimeActiveHours, system.DailyAmountCharged,
                    system.Voltage, system.Current, system.Power, system.RelayState, system.CoverState, system.IsOverloaded,
                    system.GeneratorCapacity, system.PricePlanId, system.DeviceGroupId,
                    PricePlan = system.PricePlan == null ? null : new {
                        system.PricePlan.Id, system.PricePlan.Band, system.PricePlan.Name,
                        system.PricePlan.PricePerKwh,
                        system.PricePlan.LoyaltyDiscountEnabled,
                        system.PricePlan.LoyaltyThresholdKwh,
                        system.PricePlan.LoyaltyDiscountPercent
                    },
                    MeterOnline = meterOnline
                },
                RecentUsage = logs,
                RecentTransactions = transactions
            });
        }

        // Fast endpoint for loading customer transaction history instantly from DB without IoT delays
        [Authorize(Roles = "Admin")]
        [HttpGet("systems/{id}/transactions")]
        public async Task<IActionResult> GetSystemTransactions(int id)
        {
            var transactions = await _context.Transactions
                .Where(t => t.SolarSystemId == id)
                .OrderByDescending(t => t.TransactionDate)
                .ToListAsync();

            return Ok(transactions);
        }

        // Endpoint for Customers to fetch their system instantly from DB
        [Authorize(Roles = "Customer")]
        [HttpGet("my-system")]
        public async Task<IActionResult> GetMySystem([FromQuery] bool sync = false)
        {
            var systemIdClaim = User.Claims.FirstOrDefault(c => c.Type == "SystemId")?.Value;
            SolarSystem? system = null;

            if (!string.IsNullOrEmpty(systemIdClaim) && int.TryParse(systemIdClaim, out int systemId))
            {
                system = await _context.SolarSystems.Where(s => s.DeletedAt == null).Include(s => s.PricePlan).FirstOrDefaultAsync(s => s.Id == systemId);
            }
            else
            {
                var sub = User.FindFirst(ClaimTypes.NameIdentifier)?.Value 
                          ?? User.FindFirst(JwtRegisteredClaimNames.Sub)?.Value
                          ?? User.FindFirst("sub")?.Value;
                if (!string.IsNullOrEmpty(sub))
                {
                    system = await _context.SolarSystems.Where(s => s.DeletedAt == null).Include(s => s.PricePlan)
                        .FirstOrDefaultAsync(s => (s.CustomerEmail != null && s.CustomerEmail.ToLower() == sub.ToLower()) || s.HardwareId.ToLower() == sub.ToLower());
                }
            }

            if (system == null) return NotFound("Customer system not found");

            // Routine loads and polling read instantly from the database without blocking on remote cellular IoT.
            // Only perform synchronous hardware sync if explicitly requested (e.g. ?sync=true)
            if (sync)
            {
                try
                {
                    await SyncSystemAndApplyBilling(system);
                    await _context.SaveChangesAsync();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[MySystem] Synchronous hardware sync failed for system {Id}", system.Id);
                }
            }

            var logs = await _context.UsageLogs
                .Where(l => l.SolarSystemId == system.Id)
                .OrderByDescending(l => l.Timestamp)
                .Take(20)
                .ToListAsync();

            var transactions = await _context.Transactions
                .Where(t => t.SolarSystemId == system.Id)
                .OrderByDescending(t => t.TransactionDate)
                .ToListAsync();

            // Compute Monthly Agreement Target & Dynamic Deficit Recalculation
            decimal targetKwh = system.PricePlan?.LoyaltyThresholdKwh > 0 ? system.PricePlan.LoyaltyThresholdKwh : 1000m;
            int totalMonths = system.AgreementMonths > 0 ? system.AgreementMonths : 12;
            DateTime startDate = system.AgreementStartDate ?? system.LastBillingDate ?? DateTime.UtcNow;

            int monthsElapsed = Math.Max(0, ((DateTime.UtcNow.Year - startDate.Year) * 12) + DateTime.UtcNow.Month - startDate.Month);
            int currentMonthNum = Math.Min(totalMonths, monthsElapsed + 1);
            int remainingMonths = Math.Max(1, totalMonths - monthsElapsed);

            var monthStart = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1, 0, 0, 0, DateTimeKind.Utc);
            decimal boughtThisMonth = await _context.Transactions
                .Where(t => t.SolarSystemId == system.Id && t.Status == "Completed" && t.TransactionDate >= monthStart)
                .SumAsync(t => (decimal?)t.UnitsAdded) ?? 0m;

            decimal totalBought = system.CumulativeKwhBought;
            decimal boughtPriorToThisMonth = Math.Max(0m, totalBought - boughtThisMonth);
            decimal remainingTargetForAgreement = Math.Max(0m, targetKwh - boughtPriorToThisMonth);

            // Dynamically distribute remaining deficit/surplus across remaining months
            decimal currentMonthTarget = Math.Round(remainingTargetForAgreement / remainingMonths, 2);
            decimal currentMonthRemaining = Math.Max(0m, currentMonthTarget - boughtThisMonth);
            decimal currentMonthProgress = currentMonthTarget > 0 ? Math.Min(100m, Math.Round((boughtThisMonth / currentMonthTarget) * 100m, 1)) : 100m;

            var monthlySchedule = new {
                TotalTargetKwh = targetKwh,
                TotalMonths = totalMonths,
                CurrentMonthNumber = currentMonthNum,
                RemainingMonths = remainingMonths,
                CurrentMonthTargetKwh = currentMonthTarget,
                CurrentMonthBoughtKwh = boughtThisMonth,
                CurrentMonthRemainingKwh = currentMonthRemaining,
                CurrentMonthProgressPercent = currentMonthProgress,
                OverallProgressPercent = targetKwh > 0 ? Math.Min(100m, Math.Round((totalBought / targetKwh) * 100m, 1)) : 100m
            };

            // Include computed MeterOnline flag (true if last sync within 15 minutes)
            bool meterOnline = system.LastSyncTime.HasValue && (DateTime.UtcNow - system.LastSyncTime.Value).TotalMinutes < 15;

            return Ok(new {
                System = new {
                    system.Id, system.HardwareId, system.Status, system.AvailableUnits, system.OwnerName,
                    system.StronMeterId, system.VirtualAccountNumber, system.VirtualBankName,
                    system.CustomerEmail, system.CustomerPhone, system.PrepaidNairaBalance,
                    system.PendingWalletBalance, system.CumulativeKwhConsumed, system.CumulativeKwhBought,
                    system.LastSyncTime, system.LastSyncKwh, system.MaxLoadWatts,
                    system.DailyKwhConsumed, system.DailyTimeActiveHours, system.DailyAmountCharged,
                    system.Voltage, system.Current, system.Power, system.RelayState, system.CoverState, system.IsOverloaded,
                    system.GeneratorCapacity, system.PricePlanId, system.DeviceGroupId,
                    system.AgreementMonths, system.AgreementStartDate,
                    system.IsLoanFinanced, system.TotalProductCost, system.LoanedCapital,
                    system.MonthlyLoanInterestPercent, system.AutoRelayCutOnUnmetQuota,
                    system.AccumulatedDailyPenalty, system.DailyPenaltyPercent, system.IsRepossessionFlagged,
                    PricePlan = system.PricePlan == null ? null : new {
                        system.PricePlan.Id, system.PricePlan.Band, system.PricePlan.Name,
                        system.PricePlan.PricePerKwh,
                        system.PricePlan.LoyaltyDiscountEnabled,
                        system.PricePlan.LoyaltyThresholdKwh,
                        system.PricePlan.LoyaltyDiscountPercent,
                        system.PricePlan.TimeFloorProtectionEnabled,
                        system.PricePlan.TimeFloorRatePerHour,
                        system.PricePlan.TimeFloorMinimumKwh
                    },
                    MeterOnline = meterOnline
                },
                MonthlySchedule = monthlySchedule,
                RecentUsage = logs,
                RecentTransactions = transactions
            });
        }

        public class RegisterSystemRequest
        {
            public string HardwareId { get; set; } = string.Empty;
            public string OwnerName { get; set; } = string.Empty;
            public string StronMeterId { get; set; } = string.Empty;
            public string CustomerEmail { get; set; } = string.Empty;
            public string CustomerPhone { get; set; } = string.Empty;
            public string CustomerBvn { get; set; } = string.Empty;
            public string CustomerDob { get; set; } = "1990-01-01";
            public string CustomerAddress { get; set; } = "Lagos, Nigeria";
            public string CustomerGender { get; set; } = ""; // Gender will be selected by user/admin
            public string GeneratorCapacity { get; set; } = "2KV"; // e.g. 1KV, 2KV, 3KV, 5KV, 10KV
            public int? PricePlanId { get; set; } // optional — null means legacy/standard pricing
            public int? DeviceGroupId { get; set; } // optional — null means Ungrouped
            public int? AgreementMonths { get; set; } = 12; // Agreement duration in months (default 12)

            // Support snake_case/Squad-style names if sent directly
            public string? customer_identifier { get; set; }
            public string? first_name { get; set; }
            public string? last_name { get; set; }
            public string? mobile_num { get; set; }
            public string? email { get; set; }
            public string? bvn { get; set; }
            public string? dob { get; set; }
            public string? address { get; set; }
            public string? gender { get; set; }
        }

        [Authorize(Roles = "Admin")]
        [HttpPost("register")]
        public async Task<IActionResult> RegisterDevice([FromBody] RegisterSystemRequest request)
        {
            // Normalize alternate/snake_case/Squad request properties
            if (string.IsNullOrWhiteSpace(request.HardwareId) && !string.IsNullOrWhiteSpace(request.customer_identifier))
                request.HardwareId = request.customer_identifier;
            if (string.IsNullOrWhiteSpace(request.OwnerName) && (!string.IsNullOrWhiteSpace(request.first_name) || !string.IsNullOrWhiteSpace(request.last_name)))
                request.OwnerName = $"{request.first_name} {request.last_name}".Trim();
            if (string.IsNullOrWhiteSpace(request.CustomerEmail) && !string.IsNullOrWhiteSpace(request.email))
                request.CustomerEmail = request.email;
            if (string.IsNullOrWhiteSpace(request.CustomerPhone) && !string.IsNullOrWhiteSpace(request.mobile_num))
                request.CustomerPhone = request.mobile_num;
            if (string.IsNullOrWhiteSpace(request.CustomerBvn) && !string.IsNullOrWhiteSpace(request.bvn))
                request.CustomerBvn = request.bvn;
            if (string.IsNullOrWhiteSpace(request.CustomerDob) && !string.IsNullOrWhiteSpace(request.dob))
                request.CustomerDob = request.dob;
            if (string.IsNullOrWhiteSpace(request.CustomerAddress) && !string.IsNullOrWhiteSpace(request.address))
                request.CustomerAddress = request.address;
            if (string.IsNullOrWhiteSpace(request.CustomerGender) && !string.IsNullOrWhiteSpace(request.gender))
                request.CustomerGender = request.gender;

            if (string.IsNullOrWhiteSpace(request.HardwareId))
                return BadRequest("HardwareId is required.");

            // --- Server-side validation before calling Squad ---
            if (string.IsNullOrWhiteSpace(request.CustomerGender))
                return BadRequest("Gender is required. Please select Male or Female.");

            if (string.IsNullOrWhiteSpace(request.CustomerBvn) || request.CustomerBvn.Length != 11)
                return BadRequest("A valid 11-digit BVN is required.");

            if (string.IsNullOrWhiteSpace(request.CustomerEmail))
                return BadRequest("Customer email is required.");

            if (string.IsNullOrWhiteSpace(request.CustomerPhone))
                return BadRequest("Customer phone number is required.");

            if (string.IsNullOrWhiteSpace(request.CustomerDob))
                return BadRequest("Date of birth is required.");

            // Safe DOB parse — prevents 500 crash on malformed dates
            if (!DateTime.TryParse(request.CustomerDob, out DateTime parsedDob))
                return BadRequest($"Invalid date of birth format: '{request.CustomerDob}'. Use YYYY-MM-DD.");

            string formattedDob = parsedDob.ToString("MM/dd/yyyy"); // Squad expects MM/dd/yyyy

            var existing = await _context.SolarSystems.FirstOrDefaultAsync(s => s.HardwareId == request.HardwareId);
            if (existing != null)
                return Ok(existing);

            if (request.PricePlanId.HasValue)
            {
                bool planExists = await _context.PricePlans.AnyAsync(p => p.Id == request.PricePlanId.Value);
                if (!planExists)
                    return BadRequest("Price plan not found.");
            }

            // Generate dedicated Squad Virtual Account for bank transfer payments
            _logger.LogInformation("[Register] Registering customer and generating Squad virtual account for {OwnerName}", request.OwnerName);
            
            string reqFirstName = !string.IsNullOrWhiteSpace(request.first_name) ? request.first_name.Trim() : GetFirstName(request.OwnerName);
            string reqLastName = !string.IsNullOrWhiteSpace(request.last_name) ? request.last_name.Trim() : GetLastName(request.OwnerName);

            var squadAccount = await _squadService.CreateVirtualAccountAsync(
                request.HardwareId,
                reqFirstName,
                reqLastName,
                request.CustomerEmail,
                request.CustomerPhone,
                request.CustomerBvn,
                formattedDob,
                request.CustomerAddress,
                request.CustomerGender
            );

            if (squadAccount == null || !string.IsNullOrEmpty(squadAccount.ErrorMessage) || string.IsNullOrWhiteSpace(squadAccount.VirtualAccountNumber))
            {
                bool useSandbox = _configuration.GetValue<bool>("Squad:UseSandbox");
                if (useSandbox)
                {
                    _logger.LogWarning("[Register] Squad Sandbox Virtual Account generation failed (merchant limit reached). Falling back to a simulated account for testing.");
                    squadAccount = new SquadVirtualAccountResponse
                    {
                        VirtualAccountNumber = "999" + new Random().Next(10000000, 99999999).ToString(),
                        BankName = "Guaranty Trust Bank (Simulated Sandbox)"
                    };
                }
                else
                {
                    string err = !string.IsNullOrWhiteSpace(squadAccount?.ErrorMessage)
                        ? squadAccount.ErrorMessage
                        : "Failed to generate dynamic virtual account with Squad. Please ensure the First Name, Surname, Phone number, and Date of Birth match the customer's BVN records.";
                    _logger.LogError("[Register] Squad Live Virtual Account generation failed: {Error}", err);
                    return BadRequest($"Squad Virtual Account creation failed: {err}");
                }
            }

            var newSystem = new SolarSystem
            {
                HardwareId = request.HardwareId,
                OwnerName = request.OwnerName,
                StronMeterId = request.StronMeterId,
                VirtualAccountNumber = squadAccount?.VirtualAccountNumber,
                VirtualBankName = squadAccount?.BankName ?? "Guaranty Trust Bank (Squad)",
                CustomerEmail = request.CustomerEmail,
                CustomerPhone = request.CustomerPhone,
                CustomerBvn = request.CustomerBvn,
                CustomerDob = request.CustomerDob,
                CustomerGender = request.CustomerGender,
                GeneratorCapacity = !string.IsNullOrWhiteSpace(request.GeneratorCapacity) ? request.GeneratorCapacity : "2KV",
                // Derive MaxLoadWatts from GeneratorCapacity (KV -> Watts)
                MaxLoadWatts = ResolveMaxLoadWatts(request.GeneratorCapacity),
                Status = "Locked", // New systems always start locked until customer makes first payment
                AvailableUnits = 0.0M,      // ₦0 balance — no free credit
                PrepaidNairaBalance = 0.0M, // ₦0 balance — no free credit
                CumulativeKwhBought = 0.0M,
                CumulativeKwhConsumed = 0m,
                LastSyncTime = DateTime.UtcNow,
                LastSyncKwh = 0m,
                PricePlanId = request.PricePlanId,
                DeviceGroupId = request.DeviceGroupId,
                AgreementMonths = request.AgreementMonths.HasValue && request.AgreementMonths.Value > 0 ? request.AgreementMonths.Value : 12,
                AgreementStartDate = DateTime.UtcNow
            };

            _context.SolarSystems.Add(newSystem);
            await _context.SaveChangesAsync();

            return Ok(newSystem);
        }

        [Authorize(Roles = "Admin,SuperAdmin")]
        [HttpPost("systems/{id}/retry-virtual-account")]
        public async Task<IActionResult> RetryVirtualAccount(int id, [FromBody] RetryVirtualAccountRequest? req)
        {
            var system = await _context.SolarSystems.FindAsync(id);
            if (system == null) return NotFound("System not found.");

            if (req != null)
            {
                if (!string.IsNullOrWhiteSpace(req.CustomerBvn)) system.CustomerBvn = req.CustomerBvn.Trim();
                if (!string.IsNullOrWhiteSpace(req.CustomerDob)) system.CustomerDob = req.CustomerDob.Trim();
                if (!string.IsNullOrWhiteSpace(req.CustomerPhone)) system.CustomerPhone = req.CustomerPhone.Trim();
                if (!string.IsNullOrWhiteSpace(req.OwnerName)) system.OwnerName = req.OwnerName.Trim();
            }

            string formattedDob = system.CustomerDob ?? "01/01/1990";
            if (formattedDob.Contains('-'))
            {
                var parts = formattedDob.Split('-');
                if (parts.Length == 3) formattedDob = $"{parts[1]}/{parts[2]}/{parts[0]}";
            }

            var squadAccount = await _squadService.CreateVirtualAccountAsync(
                system.HardwareId,
                GetFirstName(system.OwnerName),
                GetLastName(system.OwnerName),
                system.CustomerEmail,
                system.CustomerPhone,
                system.CustomerBvn,
                formattedDob,
                "Nigeria",
                system.CustomerGender
            );

            if (squadAccount != null && string.IsNullOrEmpty(squadAccount.ErrorMessage) && !string.IsNullOrWhiteSpace(squadAccount.VirtualAccountNumber))
            {
                system.VirtualAccountNumber = squadAccount.VirtualAccountNumber;
                system.VirtualBankName = squadAccount.BankName;
                await _context.SaveChangesAsync();
                return Ok(new { success = true, virtualAccountNumber = system.VirtualAccountNumber, bankName = system.VirtualBankName, message = "Virtual account generated successfully." });
            }

            return BadRequest(squadAccount?.ErrorMessage ?? "Failed to generate virtual account with Squad. Please check BVN and date of birth.");
        }

        public class RetryVirtualAccountRequest
        {
            public string? CustomerBvn { get; set; }
            public string? CustomerDob { get; set; }
            public string? CustomerPhone { get; set; }
            public string? OwnerName { get; set; }
        }

        public class UpdateAgreementMonthsRequest
        {
            public int AgreementMonths { get; set; } = 12;
        }

        public class UpdateLoanConfigRequest
        {
            public bool IsLoanFinanced { get; set; }
            public decimal? TotalProductCost { get; set; }         // applies to ALL customers (loan & direct)
            public decimal? LoanedCapital { get; set; }            // loan customers only
            public decimal MonthlyLoanInterestPercent { get; set; } = 10.0M; // loan customers only
            public bool AutoRelayCutOnUnmetQuota { get; set; }     // applies to ALL customers
            public decimal DailyPenaltyPercent { get; set; } = 1.0M; // configurable daily penalty % after agreement ends
            // AgreementMonths intentionally removed — handled by the dedicated /agreement-months endpoint
        }

        [Authorize(Roles = "Admin,SuperAdmin")]
        [HttpPost("systems/{id}/loan-config")]
        public async Task<IActionResult> UpdateLoanConfig(int id, [FromBody] UpdateLoanConfigRequest req)
        {
            var system = await _context.SolarSystems.FindAsync(id);
            if (system == null) return NotFound("System not found.");

            system.IsLoanFinanced = req.IsLoanFinanced;
            system.TotalProductCost = req.TotalProductCost;
            system.LoanedCapital = req.LoanedCapital;
            if (req.MonthlyLoanInterestPercent > 0)
            {
                system.MonthlyLoanInterestPercent = req.MonthlyLoanInterestPercent;
            }
            system.AutoRelayCutOnUnmetQuota = req.AutoRelayCutOnUnmetQuota;
            // AgreementMonths is managed exclusively by the /agreement-months endpoint — not touched here.
            if (req.DailyPenaltyPercent > 0)
                system.DailyPenaltyPercent = req.DailyPenaltyPercent;

            await _context.SaveChangesAsync();

            _logger.LogInformation("[LoanConfig] Admin updated loan config for system {HardwareId}: LoanFinanced={IsLoanFinanced}, Cost={Cost}, Loan={Loan}, AutoCut={AutoCut}",
                system.HardwareId, system.IsLoanFinanced, system.TotalProductCost, system.LoanedCapital, system.AutoRelayCutOnUnmetQuota);

            return Ok(new {
                success = true,
                message = "Loan financing configuration saved successfully.",
                system.IsLoanFinanced,
                system.TotalProductCost,
                system.LoanedCapital,
                system.MonthlyLoanInterestPercent,
                system.AutoRelayCutOnUnmetQuota,
                system.DailyPenaltyPercent,
                system.AgreementMonths,
                system.IsRepossessionFlagged
            });
        }

        /// <summary>
        /// Retrieves detailed loan summary calculations for a system (total cost, loaned capital, interest,
        /// repayment progress, current month top-up vs monthly quota, penalties, and repossession status).
        /// </summary>
        [Authorize(Roles = "Admin,SuperAdmin")]
        [HttpGet("systems/{id}/loan-summary")]
        public async Task<IActionResult> GetLoanSummary(int id)
        {
            var system = await _context.SolarSystems.FindAsync(id);
            if (system == null) return NotFound("System not found.");

            // Sum all completed payments for this system
            decimal totalPaid = await _context.Transactions
                .Where(t => t.SolarSystemId == id && t.Status == "Completed")
                .SumAsync(t => t.AmountPaid);

            // Compute current month payments (past 30 days or current calendar month)
            var currentMonthStart = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1);
            decimal currentMonthPaid = await _context.Transactions
                .Where(t => t.SolarSystemId == id && t.Status == "Completed" && t.TransactionDate >= currentMonthStart)
                .SumAsync(t => t.AmountPaid);

            var summary = LoanContractService.CalculateLoanSummary(system, totalPaid, currentMonthPaid);

            return Ok(new {
                system.Id,
                system.HardwareId,
                system.OwnerName,
                system.IsLoanFinanced,
                system.AutoRelayCutOnUnmetQuota,
                system.RelayState,
                Loan = summary
            });
        }

        [Authorize(Roles = "Admin,SuperAdmin")]
        [HttpPost("systems/{id}/agreement-months")]
        public async Task<IActionResult> UpdateAgreementMonths(int id, [FromBody] UpdateAgreementMonthsRequest req)
        {
            var system = await _context.SolarSystems.FindAsync(id);
            if (system == null) return NotFound("System not found.");

            if (req.AgreementMonths > 0)
            {
                system.AgreementMonths = req.AgreementMonths;
                if (!system.AgreementStartDate.HasValue) system.AgreementStartDate = DateTime.UtcNow;
                await _context.SaveChangesAsync();
            }

            return Ok(new { success = true, agreementMonths = system.AgreementMonths, message = "Agreement duration updated successfully." });
        }

        [Authorize(Roles = "Admin,SuperAdmin")]
        [HttpDelete("systems/{id}")]
        public async Task<IActionResult> DeleteSystem(int id)
        {
            // Soft-delete: set DeletedAt timestamp. The record moves to the Recycle Bin.
            // A background process or admin action permanently deletes after 30 days.
            var system = await _context.SolarSystems.FindAsync(id);
            if (system == null) return NotFound("Customer system not found.");

            system.DeletedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync();

            _logger.LogInformation("[SoftDelete] Admin soft-deleted solar system {HardwareId} (ID: {Id}, Owner: {OwnerName}) at {DeletedAt}", system.HardwareId, system.Id, system.OwnerName, system.DeletedAt);

            return Ok(new { success = true, message = $"Customer {system.OwnerName} ({system.HardwareId}) was moved to Recycle Bin. It will be permanently deleted in 30 days." });
        }

        /// <summary>
        /// List soft-deleted systems (Recycle Bin). Returns systems deleted within the last 30 days.
        /// </summary>
        [Authorize(Roles = "Admin,SuperAdmin")]
        [HttpGet("systems/recycle-bin")]
        public async Task<IActionResult> GetRecycleBin()
        {
            var cutoff = DateTime.UtcNow.AddDays(-30);
            var deleted = await _context.SolarSystems
                .Where(s => s.DeletedAt != null && s.DeletedAt >= cutoff)
                .OrderByDescending(s => s.DeletedAt)
                .Select(s => new {
                    s.Id, s.HardwareId, s.OwnerName, s.StronMeterId,
                    s.VirtualAccountNumber, s.VirtualBankName,
                    s.CustomerEmail, s.CustomerPhone,
                    s.PrepaidNairaBalance, s.CumulativeKwhBought, s.CumulativeKwhConsumed,
                    s.AgreementMonths, s.DeletedAt,
                    DaysUntilPermanentDelete = 30 - (int)(DateTime.UtcNow - s.DeletedAt!.Value).TotalDays
                })
                .ToListAsync();
            return Ok(deleted);
        }

        /// <summary>
        /// Restore a soft-deleted system from the Recycle Bin.
        /// </summary>
        [Authorize(Roles = "Admin,SuperAdmin")]
        [HttpPost("systems/{id}/restore")]
        public async Task<IActionResult> RestoreSystem(int id)
        {
            var system = await _context.SolarSystems.FindAsync(id);
            if (system == null) return NotFound("System not found.");
            if (system.DeletedAt == null) return BadRequest("System is not in the Recycle Bin.");

            system.DeletedAt = null;
            await _context.SaveChangesAsync();

            _logger.LogInformation("[RestoreSystem] Admin restored solar system {HardwareId} (ID: {Id}, Owner: {OwnerName})", system.HardwareId, system.Id, system.OwnerName);
            return Ok(new { success = true, message = $"Customer {system.OwnerName} ({system.HardwareId}) has been restored successfully." });
        }

        /// <summary>
        /// Permanently delete a system from the Recycle Bin (irreversible).
        /// </summary>
        [Authorize(Roles = "Admin,SuperAdmin")]
        [HttpDelete("systems/{id}/permanent")]
        public async Task<IActionResult> PermanentlyDeleteSystem(int id)
        {
            var system = await _context.SolarSystems.FindAsync(id);
            if (system == null) return NotFound("System not found.");
            if (system.DeletedAt == null) return BadRequest("System must be in the Recycle Bin before permanent deletion.");

            var logs = await _context.UsageLogs.Where(l => l.SolarSystemId == id).ToListAsync();
            if (logs.Count > 0) _context.UsageLogs.RemoveRange(logs);

            var transactions = await _context.Transactions.Where(t => t.SolarSystemId == id).ToListAsync();
            if (transactions.Count > 0) _context.Transactions.RemoveRange(transactions);

            _context.SolarSystems.Remove(system);
            await _context.SaveChangesAsync();

            _logger.LogInformation("[PermanentDelete] Admin permanently deleted solar system {HardwareId} (ID: {Id}, Owner: {OwnerName})", system.HardwareId, system.Id, system.OwnerName);
            return Ok(new { success = true, message = $"Customer {system.OwnerName} ({system.HardwareId}) was permanently deleted." });
        }

        [Authorize(Roles = "Admin")]
        [HttpPost("systems/{id}/disable")]
        public async Task<IActionResult> DisableSystem(int id)
        {
            var system = await _context.SolarSystems.FindAsync(id);
            if (system == null) return NotFound();

            system.Status = "Disabled";
            system.RelayState = "0";
            if (!string.IsNullOrWhiteSpace(system.StronMeterId))
            {
                await _vendingService.SetRemoteSwitchAsync(system.StronMeterId, turnOn: false);
            }

            await _context.SaveChangesAsync();
            return Ok(system);
        }

        [Authorize(Roles = "Admin")]
        [HttpPost("systems/{id}/enable")]
        public async Task<IActionResult> EnableSystem(int id)
        {
            var system = await _context.SolarSystems.FindAsync(id);
            if (system == null) return NotFound();

            system.Status = system.PrepaidNairaBalance > 0 && system.AvailableUnits > 0 ? "Active" : "Locked";
            system.RelayState = system.Status == "Active" ? "1" : "0";
            
            if (!string.IsNullOrWhiteSpace(system.StronMeterId))
            {
                await _vendingService.SetRemoteSwitchAsync(system.StronMeterId, turnOn: system.Status == "Active");
            }

            await _context.SaveChangesAsync();
            return Ok(system);
        }

        // Dedicated relay control — locks/opens relay without changing account status
        [Authorize(Roles = "Admin")]
        [HttpPost("systems/{id}/relay-off")]
        public async Task<IActionResult> RelayOff(int id)
        {
            var system = await _context.SolarSystems.FindAsync(id);
            if (system == null) return NotFound();

            system.RelayState = "0";
            if (!string.IsNullOrWhiteSpace(system.StronMeterId))
            {
                bool success = await _vendingService.SetRemoteSwitchAsync(system.StronMeterId, turnOn: false);
                if (!success)
                    return BadRequest(new { message = "Relay command sent but meter did not confirm. Check meter connectivity." });
            }

            await _context.SaveChangesAsync();
            return Ok(new { message = "Relay opened (cut). Power supply is OFF.", system });
        }

        [Authorize(Roles = "Admin")]
        [HttpPost("systems/{id}/relay-on")]
        public async Task<IActionResult> RelayOn(int id)
        {
            var system = await _context.SolarSystems.FindAsync(id);
            if (system == null) return NotFound();

            // Only restore relay if system has credit
            if (system.AvailableUnits <= 0 || system.PrepaidNairaBalance <= 0)
                return BadRequest(new { message = "Cannot restore relay: Account has no available units or balance. Customer must top up first." });

            system.RelayState = "1";
            if (!string.IsNullOrWhiteSpace(system.StronMeterId))
            {
                bool success = await _vendingService.SetRemoteSwitchAsync(system.StronMeterId, turnOn: true);
                if (!success)
                    return BadRequest(new { message = "Relay command sent but meter did not confirm. Check meter connectivity." });
            }

            await _context.SaveChangesAsync();
            return Ok(new { message = "Relay closed. Power supply is ON.", system });
        }

        [Authorize(Roles = "Admin")]
        [HttpPost("systems/{id}/clear-tamper")]
        public async Task<IActionResult> ClearTamper(int id)
        {
            var system = await _context.SolarSystems.FindAsync(id);
            if (system == null) return NotFound();

            if (string.IsNullOrWhiteSpace(system.StronMeterId))
                return BadRequest(new { message = "No Stron meter linked to this system." });

            string? token = await _vendingService.GenerateClearTamperTokenAsync(system.StronMeterId);
            if (string.IsNullOrWhiteSpace(token))
                return BadRequest(new { message = "Failed to generate Clear Tamper token from Stron server." });

            bool sent = await _vendingService.SendTokenRemotelyAsync(system.StronMeterId, token);

            return Ok(new { 
                message = sent ? "Clear Tamper token sent to meter successfully." : "Clear Tamper token generated, but remote transmission failed. Please enter the token code manually on the keypad.",
                token = token,
                sentRemotely = sent
            });
        }

        [Authorize(Roles = "Admin")]
        [HttpPost("systems/{id}/clear-credit")]
        public async Task<IActionResult> ClearCredit(int id)
        {
            var system = await _context.SolarSystems.FindAsync(id);
            if (system == null) return NotFound();

            if (string.IsNullOrWhiteSpace(system.StronMeterId))
                return BadRequest(new { message = "No Stron meter linked to this system." });

            string? token = await _vendingService.GenerateClearCreditTokenAsync(system.StronMeterId);
            if (string.IsNullOrWhiteSpace(token))
                return BadRequest(new { message = "Failed to generate Clear Credit token from Stron server." });

            bool sent = await _vendingService.SendTokenRemotelyAsync(system.StronMeterId, token);

            // Resets units in database too
            system.AvailableUnits = 0;
            system.PrepaidNairaBalance = 0;
            system.Status = "Locked";
            system.RelayState = "0";
            await _context.SaveChangesAsync();

            return Ok(new { 
                message = sent ? "Clear Credit token sent to meter successfully. Credit reset." : "Clear Credit token generated, but remote transmission failed. Please enter the token code manually on the keypad to reset credit.",
                token = token,
                sentRemotely = sent
            });
        }

        [Authorize(Roles = "Admin")]
        [HttpPost("systems/{id}/send-token")]
        public async Task<IActionResult> SendToken(int id, [FromBody] SendTokenRequest request)
        {
            var system = await _context.SolarSystems.FindAsync(id);
            if (system == null) return NotFound();

            if (string.IsNullOrWhiteSpace(system.StronMeterId))
                return BadRequest(new { message = "No Stron meter linked to this system." });

            if (string.IsNullOrWhiteSpace(request.Token))
                return BadRequest(new { message = "Token value is required." });

            bool sent = await _vendingService.SendTokenRemotelyAsync(system.StronMeterId, request.Token);
            if (!sent)
                return BadRequest(new { message = "Failed to send token remotely to the meter. Check meter connectivity." });

            return Ok(new { message = "Token successfully transmitted to the meter." });
        }

        [Authorize(Roles = "Admin")]
        [HttpPost("systems/{id}/redeem-wallet")]
        public async Task<IActionResult> AdminRedeemWallet(int id)
        {
            var system = await _context.SolarSystems.Where(s => s.DeletedAt == null).Include(s => s.PricePlan).FirstOrDefaultAsync(s => s.Id == id);
            if (system == null) return NotFound("Solar system not found.");

            if (string.IsNullOrWhiteSpace(system.StronMeterId))
                return BadRequest("No meter is linked to this system.");

            decimal rate = PricingEngine.ResolveRate(system);
            decimal minThreshold = 0.1m * rate;
            if (system.PendingWalletBalance < minThreshold)
                return BadRequest($"Pending wallet balance (N{system.PendingWalletBalance:N2}) is below the minimum threshold (N{minThreshold:N2}) to vend 0.1 kWh.");

            decimal unitsToReceive = Math.Round(system.PendingWalletBalance / rate, 1, MidpointRounding.AwayFromZero);
            if (unitsToReceive < 0.1m) unitsToReceive = 0.1m;

            var vendResult = await _vendingService.GenerateVendingTokenAsync(system.StronMeterId, unitsToReceive, isVendByUnit: true);
            if (vendResult == null || string.IsNullOrWhiteSpace(vendResult.Token))
                return BadRequest("The meter vending server could not generate a token. Balance is preserved in wallet.");

            string stsToken = vendResult.Token;
            decimal actualUnitsVended = vendResult.Units > 0 ? vendResult.Units : unitsToReceive;
            bool otaSuccess = await _vendingService.SendTokenRemotelyAsync(system.StronMeterId, stsToken);

            decimal usedAmount = Math.Round(actualUnitsVended * rate, 2);
            decimal walletAfter = Math.Max(0m, system.PendingWalletBalance - usedAmount);

            var tx = new Transaction
            {
                SolarSystemId = system.Id,
                // Wallet funds were already counted in AmountPaid when the payment arrived.
                AmountPaid = 0m,
                UnitsAdded = actualUnitsVended,
                UsedAmount = usedAmount,
                AddedToWallet = 0m,
                WalletBalanceAfter = walletAfter,
                RateAtTime = rate,
                Status = "Completed",
                StsToken = stsToken,
                PaymentReference = "ADMIN_WALLET_" + DateTime.UtcNow.ToString("yyyyMMddHHmmss"),
                TransactionDate = DateTime.UtcNow,
                IsDeliveredToMeter = otaSuccess
            };

            system.AvailableUnits += actualUnitsVended;
            system.PrepaidNairaBalance += usedAmount;
            system.CumulativeKwhBought += actualUnitsVended;
            system.PendingWalletBalance = walletAfter;

            if (system.AvailableUnits > 0 || system.PrepaidNairaBalance > 0)
            {
                system.Status = "Active";
                system.RelayState = "1";
                await _vendingService.SetRemoteSwitchAsync(system.StronMeterId, turnOn: true);
            }

            _context.Transactions.Add(tx);
            await _context.SaveChangesAsync();

            return Ok(new
            {
                success = true,
                token = stsToken,
                unitsAdded = actualUnitsVended,
                walletBalance = walletAfter,
                message = $"Successfully vended {actualUnitsVended:F2} kWh from wallet to meter {system.StronMeterId}."
            });
        }

        /// <summary>
        /// Safely rectifies PrepaidNairaBalance and meter kWh using the higher of the two values
        /// (when both or either needs alignment) without double-counting AmountPaid in history.
        /// </summary>
        [Authorize(Roles = "Admin,SuperAdmin")]
        [HttpPost("systems/{id}/rectify-balance")]
        public async Task<IActionResult> RectifyBalance(int id)
        {
            var system = await _context.SolarSystems
                .Where(s => s.DeletedAt == null)
                .Include(s => s.PricePlan)
                .FirstOrDefaultAsync(s => s.Id == id);
            if (system == null) return NotFound("Solar system not found.");
            if (string.IsNullOrWhiteSpace(system.StronMeterId))
                return BadRequest(new { message = "No Stron meter linked to this system." });

            var liveStatus = await _vendingService.QueryMeterStatusAsync(system.StronMeterId, DateTime.UtcNow);
            if (liveStatus != null)
            {
                system.AvailableUnits = liveStatus.ResidualAmount;
                system.LastSyncTime = DateTime.UtcNow;
                system.LastSyncKwh = liveStatus.CumulativeConsumption;
            }

            decimal rate = PricingEngine.ResolveRate(system);
            decimal kwhValueNaira = Math.Round(system.AvailableUnits * rate, 2);

            if (kwhValueNaira > system.PrepaidNairaBalance + 1m)
            {
                system.PrepaidNairaBalance = kwhValueNaira;
                await _context.SaveChangesAsync();
                return Ok(new { message = $"Rectified Naira balance to ₦{system.PrepaidNairaBalance:N2} to match {system.AvailableUnits:F2} kWh on meter." });
            }

            decimal nairaDiff = system.PrepaidNairaBalance - kwhValueNaira;
            decimal minThreshold = 0.1m * rate;
            if (nairaDiff >= minThreshold)
            {
                decimal unitsToVend = Math.Round(nairaDiff / rate, 1, MidpointRounding.AwayFromZero);
                if (unitsToVend < 0.1m) unitsToVend = 0.1m;

                var vendResult = await _vendingService.GenerateVendingTokenAsync(system.StronMeterId, unitsToVend, isVendByUnit: true);
                if (vendResult == null || string.IsNullOrWhiteSpace(vendResult.Token))
                    return BadRequest(new { message = "Stron server could not generate rectification token." });

                decimal actualUnits = vendResult.Units > 0 ? vendResult.Units : unitsToVend;
                bool otaSuccess = await _vendingService.SendTokenRemotelyAsync(system.StronMeterId, vendResult.Token);

                var tx = new Transaction
                {
                    SolarSystemId = system.Id,
                    AmountPaid = 0m, // Rectification only — never inflate Payment Progress
                    UnitsAdded = actualUnits,
                    UsedAmount = Math.Round(actualUnits * rate, 2),
                    AddedToWallet = 0m,
                    WalletBalanceAfter = system.PendingWalletBalance,
                    RateAtTime = rate,
                    Status = "Completed",
                    StsToken = vendResult.Token,
                    PaymentReference = "ADMIN_RECTIFY_" + DateTime.UtcNow.ToString("yyyyMMddHHmmss"),
                    TransactionDate = DateTime.UtcNow,
                    IsDeliveredToMeter = otaSuccess
                };

                system.AvailableUnits += actualUnits;
                system.CumulativeKwhBought += actualUnits;
                if (system.AvailableUnits > 0 || system.PrepaidNairaBalance > 0)
                {
                    system.Status = "Active";
                    system.RelayState = "1";
                    await _vendingService.SetRemoteSwitchAsync(system.StronMeterId, turnOn: true);
                }

                _context.Transactions.Add(tx);
                await _context.SaveChangesAsync();

                return Ok(new
                {
                    token = vendResult.Token,
                    message = $"Rectified meter: vended +{actualUnits:F2} kWh to match ₦{system.PrepaidNairaBalance:N2}."
                });
            }

            await _context.SaveChangesAsync();
            return Ok(new { message = "Naira balance and meter kWh are already aligned." });
        }

        // Helper Split Name Methods for Squad Model
        private string GetFirstName(string fullName)
        {
            if (string.IsNullOrWhiteSpace(fullName)) return "Customer";
            var parts = fullName.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return parts.Length > 0 ? parts[0] : "Customer";
        }

        // Helper to parse numeric kW from a string like "2KV".
        /// <summary>
        /// The load ceiling in watts for a stored capacity code.
        ///
        /// Prefers the managed capacity list, where the figure is stated rather than inferred.
        /// Reading digits out of a code only works while every code is a whole number of KV:
        /// "7.5KV" reduces to 75, and therefore to a 75000W ceiling instead of 7500W - ten
        /// times too high, which is a relay that never trips. The parser stays as the fallback
        /// for any code with no matching row.
        /// </summary>
        private int ResolveMaxLoadWatts(string capacity)
        {
            if (string.IsNullOrWhiteSpace(capacity))
                return ParseCapacityKw(capacity) * 1000 * 90 / 100;

            var match = _context.GeneratorCapacities
                .AsNoTracking()
                .FirstOrDefault(c => c.Code == capacity);

            if (match != null && match.Watts > 0)
            {
                int pct = match.OverloadThresholdPercent > 0 ? match.OverloadThresholdPercent : 90;
                return (int)Math.Round((double)match.Watts * pct / 100.0);
            }

            return ParseCapacityKw(capacity) * 1000 * 90 / 100;
        }

        private static int ParseCapacityKw(string capacity)
        {
            if (string.IsNullOrWhiteSpace(capacity))
                return 2; // Default fallback
            var numeric = new string(capacity.Where(char.IsDigit).ToArray());
            if (int.TryParse(numeric, out var kw))
                return kw;
            return 2;
        }

        private string GetLastName(string fullName)
        {
            if (string.IsNullOrWhiteSpace(fullName)) return "User";
            var parts = fullName.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return parts.Length > 1 ? parts[parts.Length - 1] : "User";
        }

        public class AssignGroupRequest
        {
            public int? DeviceGroupId { get; set; }
        }

        [Authorize(Roles = "Admin")]
        [HttpPost("systems/{id}/group")]
        public async Task<IActionResult> AssignGroup(int id, [FromBody] AssignGroupRequest request)
        {
            var system = await _context.SolarSystems.FindAsync(id);
            if (system == null) return NotFound("Solar system not found.");

            if (request.DeviceGroupId.HasValue)
            {
                bool exists = await _context.DeviceGroups.AnyAsync(g => g.Id == request.DeviceGroupId.Value);
                if (!exists) return BadRequest("Device group not found.");
            }

            system.DeviceGroupId = request.DeviceGroupId;
            await _context.SaveChangesAsync();

            return Ok(system);
        }
        [Authorize(Roles = "Customer")]
        [HttpPost("my-system/reset-overload")]
        public async Task<IActionResult> CustomerResetOverload()
        {
            var systemIdClaim = User.Claims.FirstOrDefault(c => c.Type == "SystemId")?.Value;
            if (string.IsNullOrEmpty(systemIdClaim) || !int.TryParse(systemIdClaim, out int systemId))
            {
                return Unauthorized();
            }

            return await PerformOverloadReset(systemId);
        }

        [Authorize(Roles = "Admin")]
        [HttpPost("systems/{id}/reset-overload")]
        public async Task<IActionResult> AdminResetOverload(int id)
        {
            return await PerformOverloadReset(id);
        }

        private async Task<IActionResult> PerformOverloadReset(int systemId)
        {
            var system = await _context.SolarSystems.FindAsync(systemId);
            if (system == null) return NotFound(new { message = "Solar system not found." });

            // Check 1: Must have energy units in meter
            if (system.AvailableUnits <= 0 && system.PrepaidNairaBalance <= 0)
            {
                return BadRequest(new { 
                    success = false, 
                    message = "Cannot switch ON: Your meter has 0 available units. Please recharge your account first." 
                });
            }

            if (string.IsNullOrWhiteSpace(system.StronMeterId))
            {
                return BadRequest(new { success = false, message = "No meter is linked to this system." });
            }

            // Check 2: Query live meter status to verify overload is not still plugged in
            try
            {
                var liveStatus = await _vendingService.QueryMeterStatusAsync(system.StronMeterId, DateTime.UtcNow);
                if (liveStatus != null)
                {
                    system.Power = liveStatus.Power;
                    system.Voltage = liveStatus.Voltage;
                    system.Current = liveStatus.Current;
                    system.LastSyncTime = DateTime.UtcNow;

                    if (liveStatus.Power > system.MaxLoadWatts)
                    {
                        system.IsOverloaded = true;
                        system.RelayState = "0";
                        system.Status = "Locked";
                        await _context.SaveChangesAsync();

                        return BadRequest(new { 
                            success = false, 
                            message = $"Cannot switch ON: Overload is still active! Current draw is {liveStatus.Power:F0}W which exceeds your {system.MaxLoadWatts}W limit. Please disconnect heavy appliances (heaters, boiling rings, etc.) and try again." 
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to query live meter status before overload reset for meter {MeterId}", system.StronMeterId);
            }

            // Check 3: Turn relay back ON via Stron API
            bool success = await _vendingService.SetRemoteSwitchAsync(system.StronMeterId, turnOn: true);

            system.Status = "Active";
            system.RelayState = "1";
            system.IsOverloaded = false;
            await _context.SaveChangesAsync();

            if (!success)
            {
                return Ok(new { 
                    success = true, 
                    message = "Overload status cleared and switch command queued. Since the meter is currently offline, power will restore automatically as soon as it reconnects to cellular signal.",
                    system = new {
                        system.Id,
                        system.Status,
                        system.RelayState,
                        system.IsOverloaded
                    }
                });
            }

            return Ok(new { 
                success = true, 
                message = "Power switched ON successfully! Relay is closed and electricity is restored.",
                system = new {
                    system.Id,
                    system.Status,
                    system.RelayState,
                    system.IsOverloaded
                }
            });
        }
    }

    public class SendTokenRequest
    {
        public string Token { get; set; } = string.Empty;

    }
}

