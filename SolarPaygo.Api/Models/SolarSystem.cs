namespace SolarPaygo.Api.Models
{
    public class SolarSystem
    {
        public int Id { get; set; }
        public string HardwareId { get; set; } = string.Empty;
        public string Status { get; set; } = "Active"; // Active, Locked, Disabled
        public decimal AvailableUnits { get; set; }
        public string? OwnerName { get; set; }

        // Stron STE18-G Prepaid Meter Integration
        public string? StronMeterId { get; set; }
        
        // Squad Virtual Account Details
        public string? VirtualAccountNumber { get; set; }
        public string? VirtualBankName { get; set; } = "Guaranty Trust Bank (Squad)";
        public string? CustomerEmail { get; set; }
        public string? CustomerPhone { get; set; }
        public string? CustomerBvn { get; set; }
        public string? CustomerDob { get; set; } = "1990-01-01";
        public string? CustomerGender { get; set; } = "1"; // 1=Male,2=Female,3=Other

        // Hybrid Billing Fields
        public decimal PrepaidNairaBalance { get; set; }
        public decimal CumulativeKwhConsumed { get; set; }
        public DateTime? LastSyncTime { get; set; }
        public decimal LastSyncKwh { get; set; }

        // Pending Wallet: naira paid but not yet converted into a vended token (either below
        // the per-customer minimum threshold, or a leftover remainder after a conversion).
        // Entirely separate from PrepaidNairaBalance, which continues to feed the daily
        // hybrid-billing/relay-lock subsystem untouched.
        public decimal PendingWalletBalance { get; set; } = 0.0M;

        // Daily Watermark Billing & Overload Fields
        public int MaxLoadWatts { get; set; } = 400; // Configurable max load threshold
        public DateTime? LastBillingDate { get; set; }
        public decimal DailyKwhConsumed { get; set; }
        public decimal DailyTimeActiveHours { get; set; }
        public decimal DailyAmountCharged { get; set; }

        // Live Telemetry (Synced from Stron Meter)
        public decimal Voltage { get; set; } = 230; // V (default)
        public decimal Current { get; set; } // A
        public decimal Power { get; set; } // W
        public string RelayState { get; set; } = "1"; // "1" = closed/on, "0" = open/off
        public string CoverState { get; set; } = "0"; // "0" = normal, "1" = tampered

        // New properties for unit history and generator capacity tracking
        public decimal CumulativeKwhBought { get; set; } = 0.0M;
        public string GeneratorCapacity { get; set; } = "2KV";

        // Assigned Price Plan (Band). Null means legacy hardcoded pricing — preserves
        // existing billing behavior for any customer not explicitly assigned a band.
        public int? PricePlanId { get; set; }
        public PricePlan? PricePlan { get; set; }

        // True once a low-balance alert email has been sent for the CURRENT low-balance
        // episode. Reset to false once the balance recovers, so the next dip sends a fresh
        // alert instead of staying silent forever or re-sending every poll cycle.
        // Tracks if the system was tripped by power overload
        public bool IsOverloaded { get; set; } = false;

        // Custom customer login password (optional; falls back to HardwareId if null/empty)
        public string? CustomerPassword { get; set; }

        public bool LowBalanceNotified { get; set; } = false;

        // Agreement Target Period (Months)
        public int AgreementMonths { get; set; } = 12;
        public DateTime? AgreementStartDate { get; set; }

        // Soft-Delete (Recycle Bin): set to DateTime when admin soft-deletes.
        // Null means the record is live. Background job permanently deletes after 30 days.
        public DateTime? DeletedAt { get; set; }

        // Assigned Device Group/Tab. Null means Ungrouped / default view.
        public int? DeviceGroupId { get; set; }
        public DeviceGroup? DeviceGroup { get; set; }

        // --- IDIASCO EXTERNAL LOAN FINANCING SCHEME (OPTIONAL) ---
        // For external products where customer couldn't pay full amount and Idiasco loaned capital.
        public bool IsLoanFinanced { get; set; } = false;
        public decimal? TotalProductCost { get; set; } // e.g. 2,500,000 NGN
        public decimal? LoanedCapital { get; set; } // e.g. 1,000,000 NGN loaned by Idiasco
        public decimal MonthlyLoanInterestPercent { get; set; } = 10.0M; // 10% monthly interest on loaned capital
        public bool AutoRelayCutOnUnmetQuota { get; set; } = false; // When true: at month end, cut relay if monthly quota unmet; auto-close when quota paid
        public decimal AccumulatedDailyPenalty { get; set; } = 0.0M; // daily penalty accumulated on unpaid balance after agreement duration + 1 day grace
        public decimal DailyPenaltyPercent { get; set; } = 1.0M; // configurable daily penalty rate (default 1%). Applied after agreement + grace period ends.
        public DateTime? LastPenaltyAccrualDate { get; set; } // Tracks the last day penalty was accrued
        public bool IsRepossessionFlagged { get; set; } = false; // Triggered when remaining unpaid balance + penalties >= TotalProductCost
    }
}
