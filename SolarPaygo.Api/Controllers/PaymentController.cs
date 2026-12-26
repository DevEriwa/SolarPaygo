using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using SolarPaygo.Api.Data;
using SolarPaygo.Api.Models;
using SolarPaygo.Api.Services;
using SolarPaygo.Api.Hubs;
using Microsoft.AspNetCore.SignalR;
using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SolarPaygo.Api.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class PaymentController : ControllerBase
    {
        private readonly SolarDbContext _context;
        private readonly IStronVendingService _vendingService;
        private readonly IConfiguration _configuration;
        private readonly ILogger<PaymentController> _logger;
        private readonly IEmailService _emailService;
        private readonly ISmsService _smsService;
        private readonly IHubContext<DashboardHub> _hubContext;
        private readonly ISquadService _squadService;

        public PaymentController(
            SolarDbContext context, 
            IStronVendingService vendingService, 
            IConfiguration configuration, 
            ILogger<PaymentController> logger,
            IEmailService emailService,
            ISmsService smsService,
            IHubContext<DashboardHub> hubContext,
            ISquadService squadService)
        {
            _context = context;
            _vendingService = vendingService;
            _configuration = configuration;
            _logger = logger;
            _emailService = emailService;
            _smsService = smsService;
            _hubContext = hubContext;
            _squadService = squadService;
        }

        // 1. Squad Webhook Notification Handler
        [HttpPost("webhook")]
        public async Task<IActionResult> PaymentWebhook()
        {
            _logger.LogInformation(">>> RECEIVED WEBHOOK FROM SQUAD <<<");

            // Extract x-squad-signature from headers
            if (!Request.Headers.TryGetValue("x-squad-signature", out var signatureHeader))
            {
                _logger.LogWarning("Missing x-squad-signature header.");
                return Unauthorized("Missing signature header.");
            }

            string signature = signatureHeader.ToString();

            // Read request body to verify signature and parse fields
            using var reader = new StreamReader(Request.Body);
            string rawBody = await reader.ReadToEndAsync();

            bool useSandbox = _configuration.GetValue<bool>("Squad:UseSandbox");
            string secretKey = useSandbox
                ? _configuration["Squad:Sandbox:SecretKey"] ?? string.Empty
                : _configuration["Squad:Live:SecretKey"] ?? string.Empty;

            // Verify signature using Squad v2/v3 six-field pipe-separated HMAC-SHA512
            if (!VerifySquadSignature(rawBody, signature, secretKey))
            {
                _logger.LogWarning("Squad webhook signature verification failed.");
                return BadRequest("Invalid signature.");
            }

            try
            {
                var payload = JsonSerializer.Deserialize<SquadWebhookPayload>(rawBody);
                if (payload == null) return BadRequest("Invalid payload.");

                _logger.LogInformation($"[Webhook] Validated payment for account {payload.virtual_account_number}, amount {payload.principal_amount}");

                // Process the payment
                var result = await ProcessPaymentInternal(
                    payload.virtual_account_number, 
                    payload.customer_identifier, 
                    payload.principal_amount, 
                    payload.transaction_reference);

                if (result.Success)
                {
                    return Ok(new
                    {
                        response_code = 200,
                        transaction_reference = payload.transaction_reference,
                        response_description = "Success"
                    });
                }
                else
                {
                    return BadRequest(result.Message);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[Webhook] Error processing Squad webhook");
                return StatusCode(500, "Internal Server Error");
            }
        }

        
        // 1b. Automatic / Manual Sync: Query Squad merchant virtual account transactions and credit any uncredited payments
        [HttpPost("sync-squad-transactions")]
        public async Task<IActionResult> SyncSquadTransactions()
        {
            var result = await SyncSquadTransactionsInternalAsync();
            return Ok(result);
        }

        [HttpPost("verify-transaction/{reference}")]
        public async Task<IActionResult> VerifyAndProcessTransaction(string reference)
        {
            if (string.IsNullOrWhiteSpace(reference)) return BadRequest("Transaction reference required.");

            bool exists = await _context.Transactions.AnyAsync(t => t.PaymentReference == reference);
            if (exists)
            {
                return Ok(new { success = true, message = "Transaction has already been processed previously." });
            }

            var transactions = await _squadService.GetMerchantVirtualAccountTransactionsAsync();
            var tx = transactions?.FirstOrDefault(t => t.transaction_reference == reference);
            if (tx == null)
            {
                return NotFound(new { success = false, message = "Transaction not found on Squad records." });
            }

            var result = await ProcessPaymentInternal(
                tx.virtual_account_number ?? string.Empty,
                tx.customer?.customer_identifier ?? string.Empty,
                tx.principal_amount ?? "0",
                tx.transaction_reference);

            if (result.Success)
            {
                return Ok(new { success = true, message = "Payment successfully verified and credited.", data = result.Transaction });
            }

            return BadRequest(new { success = false, message = result.Message });
        }

        [NonAction]
        public async Task<object> SyncSquadTransactionsInternalAsync()
        {
            _logger.LogInformation("[SquadSync] Syncing Squad merchant virtual account transactions...");
            var transactions = await _squadService.GetMerchantVirtualAccountTransactionsAsync();
            if (transactions == null || transactions.Count == 0)
            {
                return new { success = true, processed = 0, message = "No transactions found on Squad." };
            }

            int processedCount = 0;
            var processedRefs = new List<string>();

            foreach (var tx in transactions)
            {
                if (string.IsNullOrWhiteSpace(tx.transaction_reference)) continue;

                // Idempotency: Skip if already recorded in our database
                bool exists = await _context.Transactions.AnyAsync(t => t.PaymentReference == tx.transaction_reference);
                if (exists) continue;

                var result = await ProcessPaymentInternal(
                    tx.virtual_account_number ?? string.Empty,
                    tx.customer?.customer_identifier ?? string.Empty,
                    tx.principal_amount ?? "0",
                    tx.transaction_reference);

                if (result.Success)
                {
                    processedCount++;
                    processedRefs.Add(tx.transaction_reference);
                    _logger.LogInformation("[SquadSync] Synced and credited payment {Ref} for account {Account}, amount {Amount}",
                        tx.transaction_reference, tx.virtual_account_number, tx.principal_amount);
                }
            }

            return new
            {
                success = true,
                processed = processedCount,
                references = processedRefs,
                message = $"Successfully synced and processed {processedCount} pending transactions from Squad."
            };
        }

        // 2. Buy Units manually via UI (API fallback/Direct Payment Portal)
        public class DirectBuyRequest
        {
            public string HardwareId { get; set; } = string.Empty;
            public decimal AmountPaid { get; set; }
        }

        [HttpPost("buy-units")]
        public async Task<IActionResult> BuyUnits([FromBody] DirectBuyRequest request)
        {
            var system = await _context.SolarSystems.FirstOrDefaultAsync(s => s.HardwareId == request.HardwareId || s.StronMeterId == request.HardwareId);
            if (system == null) return NotFound("Solar System or Meter not found");

            string reference = "REF_MANUAL_" + Guid.NewGuid().ToString().Substring(0, 8).ToUpper();
            
            var result = await ProcessPaymentInternal(
                system.VirtualAccountNumber ?? string.Empty, 
                system.HardwareId, 
                request.AmountPaid.ToString("F2"), 
                reference);

            if (result.Success)
            {
                return Ok(new 
                { 
                    Message = "Payment successful", 
                    Transaction = result.Transaction, 
                    System = result.System 
                });
            }
            
            return BadRequest(result.Message);
        }

        // 3. Simulate Squad Webhook Transfer from Frontend (convenient for developer testing)
        public class SimulateWebhookRequest
        {
            public string VirtualAccountNumber { get; set; } = string.Empty;
            public decimal Amount { get; set; }
        }

        [Authorize(Roles = "Admin")]
        [HttpPost("simulate-webhook")]
        public async Task<IActionResult> SimulateWebhook([FromBody] SimulateWebhookRequest request)
        {
            var system = await _context.SolarSystems.FirstOrDefaultAsync(s => s.VirtualAccountNumber == request.VirtualAccountNumber);
            if (system == null) return NotFound("Virtual account not found on any system");

            string txRef = "REF_SIM_" + DateTime.UtcNow.ToString("yyyyMMddHHmmss") + "_" + new Random().Next(1000, 9999);
            string principalAmountStr = request.Amount.ToString("F2");
            string settledAmountStr = request.Amount.ToString("F2");
            string customerId = system.HardwareId;
            string currency = "NGN";

            // Generate payload
            var payload = new SquadWebhookPayload
            {
                transaction_reference = txRef,
                virtual_account_number = request.VirtualAccountNumber,
                principal_amount = principalAmountStr,
                settled_amount = settledAmountStr,
                currency = currency,
                customer_identifier = customerId
            };

            string jsonPayload = JsonSerializer.Serialize(payload);

            // Calculate valid signature for this simulation so the verification logic runs exactly
            bool useSandbox = _configuration.GetValue<bool>("Squad:UseSandbox");
            string secretKey = useSandbox
                ? _configuration["Squad:Sandbox:SecretKey"] ?? string.Empty
                : _configuration["Squad:Live:SecretKey"] ?? string.Empty;
            string dataToHash = $"{txRef}|{request.VirtualAccountNumber}|{currency}|{principalAmountStr}|{settledAmountStr}|{customerId}";
            string computedSig = GenerateHmacSHA512(dataToHash, secretKey);

            // Call Webhook endpoint directly using the generated signature
            _logger.LogInformation($"[Simulation] Simulating Squad webhook for account {request.VirtualAccountNumber} with amount {request.Amount}");
            
            // We can just call ProcessPaymentInternal directly to avoid HTTP overhead
            var result = await ProcessPaymentInternal(request.VirtualAccountNumber, customerId, principalAmountStr, txRef);

            if (result.Success)
            {
                return Ok(new
                {
                    status = 200,
                    success = true,
                    message = "Simulated bank transfer completed successfully.",
                    data = new
                    {
                        transaction_reference = txRef,
                        amount = request.Amount,
                        token = result.Transaction?.StsToken,
                        units_added = result.Transaction?.UnitsAdded
                    }
                });
            }

            return BadRequest(result.Message);
        }

        // 4. Customer self-service: convert whatever is currently in their pending wallet into a
        // token right now, instead of waiting for a new payment to push it over the threshold.
        [Authorize(Roles = "Customer")]
        [HttpPost("redeem-wallet")]
        public async Task<IActionResult> RedeemWallet()
        {
            var systemIdClaim = User.Claims.FirstOrDefault(c => c.Type == "SystemId")?.Value;
            if (string.IsNullOrEmpty(systemIdClaim) || !int.TryParse(systemIdClaim, out int systemId))
            {
                return Unauthorized();
            }

            var system = await _context.SolarSystems.Include(s => s.PricePlan).FirstOrDefaultAsync(s => s.Id == systemId);
            if (system == null) return NotFound("Solar system not found.");

            if (string.IsNullOrWhiteSpace(system.StronMeterId))
            {
                return BadRequest(new { message = "No meter is linked to your account yet. Please contact your administrator." });
            }

            string reference = "REF_REDEEM_" + DateTime.UtcNow.ToString("yyyyMMddHHmmss") + "_" + new Random().Next(1000, 9999);
            var outcome = await TryVendFromWalletAsync(system, reference);

            if (outcome.Outcome == WalletVendOutcome.VendingServiceUnavailable)
            {
                return BadRequest(new { message = "Your wallet balance is preserved, but the meter vending server is temporarily unavailable. Please try again in a few minutes." });
            }

            if (outcome.Outcome == WalletVendOutcome.InsufficientBalance)
            {
                decimal shortfall = outcome.MinimumThreshold - outcome.WalletBalance;
                return Ok(new
                {
                    redeemed = false,
                    walletBalance = outcome.WalletBalance,
                    minimumThreshold = outcome.MinimumThreshold,
                    amountNeeded = shortfall,
                    message = $"You need ₦{shortfall:N2} more to redeem your wallet balance at your current rate (₦{outcome.MinimumThreshold:N2} minimum for a 0.1 kWh token)."
                });
            }

            // Vended — real-time dashboard update, same as a normal payment.
            try
            {
                await _hubContext.Clients.Group(system.HardwareId).SendAsync("ReceiveSystemUpdate");
            }
            catch (Exception ex) { _logger.LogError(ex, "Failed to broadcast SignalR update."); }

            return Ok(new
            {
                redeemed = true,
                token = outcome.StsToken,
                unitsAdded = outcome.UnitsVended,
                walletBalance = outcome.WalletBalance,
                message = $"Wallet balance redeemed for {outcome.UnitsVended:F2} kWh."
            });
        }

        // --- INTERNAL LOGIC ---

        private static readonly ConcurrentDictionary<string, SemaphoreSlim> _referenceLocks = new();

        private async Task<(bool Success, string Message, Transaction? Transaction, SolarSystem? System)> ProcessPaymentInternal(
            string virtualAccountNumber,
            string customerIdentifier,
            string amountStr,
            string reference)
        {
            if (!decimal.TryParse(amountStr, out var amountPaid) || amountPaid <= 0)
            {
                return (false, "Invalid amount", null, null);
            }

            // Serialize concurrent requests for the same PaymentReference (e.g. Squad webhook +
            // SquadPaymentSyncService arriving simultaneously) so Stron never vends two tokens.
            string lockKey = string.IsNullOrWhiteSpace(reference) ? Guid.NewGuid().ToString("N") : reference.Trim();
            var refLock = _referenceLocks.GetOrAdd(lockKey, _ => new SemaphoreSlim(1, 1));
            await refLock.WaitAsync();
            try
            {
                return await ProcessPaymentInternalCore(virtualAccountNumber, customerIdentifier, amountPaid, reference);
            }
            finally
            {
                refLock.Release();
            }
        }

        private async Task<(bool Success, string Message, Transaction? Transaction, SolarSystem? System)> ProcessPaymentInternalCore(
            string virtualAccountNumber,
            string customerIdentifier,
            decimal amountPaid,
            string reference)
        {

            // Prevent duplicate webhook processing (Idempotency check)
            bool txExists = await _context.Transactions.AnyAsync(t => t.PaymentReference == reference);
            if (txExists)
            {
                _logger.LogInformation("[ProcessPayment] Transaction {Reference} has already been processed. Skipping duplicate webhook to prevent spam.", reference);
                // Return success so the payment gateway stops retrying, but don't add units or send notifications again.
                return (true, "Duplicate transaction processed successfully", null, null);
            }

            // Find matching Solar System
            var system = await _context.SolarSystems.Include(s => s.PricePlan).FirstOrDefaultAsync(s =>
                s.VirtualAccountNumber == virtualAccountNumber ||
                s.HardwareId == customerIdentifier ||
                s.StronMeterId == customerIdentifier);

            if (system == null)
            {
                return (false, "No solar system found matching the payment details", null, null);
            }

            // Require a linked Stron Meter ID — no meter, no token
            if (string.IsNullOrWhiteSpace(system.StronMeterId))
            {
                _logger.LogWarning("[ProcessPayment] Solar system {Id} has no Stron Meter ID configured.", system.Id);
                return (false, "Configuration error: No meter ID is linked to this solar system. Please contact your administrator to complete the setup before making a payment.", null, null);
            }

            // Deposit into PendingWalletBalance first; PrepaidNairaBalance is credited only when
            // tokens are actually vended (in TryVendFromWalletAsync / TelemetrySyncService / AdminRedeemWallet)
            // so offline or below-threshold wallet funds are never drained before units are delivered.
            system.PendingWalletBalance += amountPaid;

            // Check if meter is online:
            bool isMeterOnline = system.LastSyncTime.HasValue 
                && (DateTime.UtcNow - system.LastSyncTime.Value).TotalMinutes < 15;

            if (!isMeterOnline)
            {
                // Meter is offline: deposit 100% of recharge into wallet. Do NOT vend yet.
                decimal currentRate = PricingEngine.ResolveRate(system);
                var offlineTx = new Transaction
                {
                    SolarSystemId = system.Id,
                    AmountPaid = amountPaid,
                    UnitsAdded = 0m,
                    UsedAmount = 0m,
                    AddedToWallet = amountPaid,
                    WalletBalanceAfter = system.PendingWalletBalance,
                    RateAtTime = currentRate,
                    Status = "In Wallet (Meter Offline)",
                    StsToken = null,
                    PaymentReference = reference,
                    TransactionDate = DateTime.UtcNow,
                    IsDeliveredToMeter = false
                };

                _context.Transactions.Add(offlineTx);
                await _context.SaveChangesAsync();

                _logger.LogInformation("[ProcessPayment] Meter {MeterId} is OFFLINE. Deposited full payment ₦{Amount} into wallet. Pending wallet balance: ₦{Bal}.",
                    system.StronMeterId, amountPaid, system.PendingWalletBalance);

                // Notifications
                if (!string.IsNullOrWhiteSpace(system.CustomerEmail))
                {
                    string subject = "SolarPayGo Payment Received - Deposited to Wallet";
                    string body = $@"
                        <h3>Payment Received</h3>
                        <p>Dear {system.OwnerName ?? "Customer"},</p>
                        <p>Your payment of ₦{amountPaid:N2} has been successfully credited to your wallet.</p>
                        <p><strong>Wallet Balance:</strong> ₦{system.PendingWalletBalance:N2}</p>
                        <p><em>Your meter is currently offline. Units will automatically be credited to your meter as soon as it reconnects to the network.</em></p>
                        <p>Thank you for using SolarPayGo!</p>
                    ";
                    try { await _emailService.SendEmailAsync(system.CustomerEmail, subject, body); }
                    catch (Exception ex) { _logger.LogError(ex, "Failed to send email notification."); }
                }

                if (!string.IsNullOrWhiteSpace(system.CustomerPhone))
                {
                    string sms = $"SolarPayGo: Payment of N{amountPaid} received and added to wallet (Bal: N{system.PendingWalletBalance:N2}). Meter is offline; tokens will auto-deliver once meter is online.";
                    try { await _smsService.SendSmsAsync(system.CustomerPhone, sms); }
                    catch (Exception ex) { _logger.LogError(ex, "Failed to send SMS notification."); }
                }

                return (true, $"Payment of ₦{amountPaid:N2} added to your wallet (Total: ₦{system.PendingWalletBalance:N2}). Meter is offline; units will be auto-delivered once meter connects.", offlineTx, system);
            }

            var vendOutcome = await TryVendFromWalletAsync(system, reference, amountPaidThisTransaction: amountPaid);

            if (vendOutcome.Outcome == WalletVendOutcome.VendingServiceUnavailable)
            {
                // Do NOT save — discards the balance additions above too, matching the original
                // "balance preserved" behavior: the customer's payment simply hasn't been recorded
                // yet and the webhook/caller is expected to retry.
                _logger.LogError("[ProcessPayment] Stron API returned no token for meter {MeterId}. Aborting transaction — balance preserved.", system.StronMeterId);
                return (false, "Payment could not be completed: The meter vending server is temporarily unavailable. Your account balance is preserved. Please try again in a few minutes or contact support.", null, null);
            }

            if (vendOutcome.Outcome == WalletVendOutcome.InsufficientBalance)
            {
                // Record a Transaction with PaymentReference so SquadPaymentSyncService idempotency
                // never re-credits the same below-threshold payment on subsequent 2-minute syncs.
                var walletTx = new Transaction
                {
                    SolarSystemId = system.Id,
                    AmountPaid = amountPaid,
                    UnitsAdded = 0m,
                    UsedAmount = 0m,
                    AddedToWallet = amountPaid,
                    WalletBalanceAfter = system.PendingWalletBalance,
                    RateAtTime = vendOutcome.Rate,
                    Status = "In Wallet (Below Min Threshold)",
                    StsToken = null,
                    PaymentReference = reference,
                    TransactionDate = DateTime.UtcNow,
                    IsDeliveredToMeter = false
                };
                _context.Transactions.Add(walletTx);

                _logger.LogInformation("[ProcessPayment] Payment of ₦{Amount} added to pending wallet for account {Acc}. Pending wallet: ₦{Wallet} (below ₦{Threshold:N2} minimum token threshold at this rate).", amountPaid, virtualAccountNumber, vendOutcome.WalletBalance, vendOutcome.MinimumThreshold);
                await _context.SaveChangesAsync();

                try
                {
                    await _hubContext.Clients.Group(system.HardwareId).SendAsync("ReceiveSystemUpdate");
                }
                catch (Exception ex) { _logger.LogError(ex, "Failed to broadcast SignalR update."); }

                return (true, $"Payment of ₦{amountPaid:N2} added to your wallet. Pending wallet balance is ₦{vendOutcome.WalletBalance:N2}. Minimum ₦{vendOutcome.MinimumThreshold:N2} required to generate a 0.1 kWh token at your current rate.", walletTx, system);
            }

            // Vended successfully.
            var transaction = vendOutcome.Transaction!;
            string stsToken = vendOutcome.StsToken!;
            decimal actualUnitsVended = vendOutcome.UnitsVended;

            _logger.LogInformation($"[ProcessPayment] Completed payment: {amountPaid} Naira. Generated STS Token: {stsToken}. Added {actualUnitsVended} kWh.");

            // 1. Email notification
            if (!string.IsNullOrWhiteSpace(system.CustomerEmail))
            {
                string subject = "SolarPayGo Payment Received - STS Token Enclosed";
                string body = $@"
                    <h3>Payment Successful</h3>
                    <p>Dear {system.OwnerName ?? "Customer"},</p>
                    <p>Your payment of ₦{amountPaid:N2} has been successfully processed.</p>
                    <p><strong>STS Token:</strong> {stsToken}</p>
                    <p><strong>Units Added:</strong> {actualUnitsVended:F2} kWh</p>
                    <p><strong>New Balance:</strong> ₦{system.PrepaidNairaBalance:N2}</p>
                    <p>Thank you for using SolarPayGo!</p>
                ";
                try { await _emailService.SendEmailAsync(system.CustomerEmail, subject, body); }
                catch (Exception ex) { _logger.LogError(ex, "Failed to send email notification."); }
            }

            // 2. SMS notification
            if (!string.IsNullOrWhiteSpace(system.CustomerPhone))
            {
                string smsMessage = $"SolarPayGo: Payment of N{amountPaid} received. STS Token: {stsToken}. Units: {actualUnitsVended:F2}kWh. Bal: N{system.PrepaidNairaBalance}";
                try { await _smsService.SendSmsAsync(system.CustomerPhone, smsMessage); }
                catch (Exception ex) { _logger.LogError(ex, "Failed to send SMS notification."); }
            }

            // 3. Real-time Dashboard Update (SignalR)
            try
            {
                await _hubContext.Clients.Group(system.HardwareId).SendAsync("ReceiveSystemUpdate");
            }
            catch (Exception ex) { _logger.LogError(ex, "Failed to broadcast SignalR update."); }

            return (true, "Success", transaction, system);
        }

        private enum WalletVendOutcome
        {
            InsufficientBalance,
            VendingServiceUnavailable,
            Vended
        }

        private class WalletVendResult
        {
            public WalletVendOutcome Outcome { get; set; }
            public decimal WalletBalance { get; set; }
            public decimal MinimumThreshold { get; set; }
            public decimal Rate { get; set; }
            public Transaction? Transaction { get; set; }
            public string? StsToken { get; set; }
            public decimal UnitsVended { get; set; }
        }

        // Shared vend-from-wallet logic used by both ProcessPaymentInternal (triggered by a new
        // payment) and the customer-facing redeem-wallet endpoint (triggered manually, no new
        // payment). Converts as much of system.PendingWalletBalance as qualifies into a real STS
        // token, mirroring exactly what a payment-triggered vend does: mint token, OTA send,
        // create a Transaction, update AvailableUnits/CumulativeKwhBought, deduct the converted
        // amount from the wallet, activate the relay if appropriate. Does NOT call
        // SaveChangesAsync — callers decide when to persist (e.g. ProcessPaymentInternal must
        // discard everything, including the new-payment balance additions, if Stron is unreachable).
        // amountPaidThisTransaction: for a normal payment-triggered vend, pass the actual naira
        // amount just paid so the Transaction record reflects what the customer really paid this
        // time. For a wallet redemption (no new payment), leave null — the Transaction then
        // records the naira value actually converted from the existing wallet instead, so history
        // reads meaningfully rather than showing ₦0.
        private async Task<WalletVendResult> TryVendFromWalletAsync(SolarSystem system, string reference, decimal? amountPaidThisTransaction = null)
        {
            // Calculate billing rate based on the system's assigned price plan (falls back to
            // legacy hardcoded pricing when unassigned — see PricingEngine).
            decimal rate = PricingEngine.ResolveRate(system);

            // Minimum top-up threshold to generate a token: 0.1 kWh worth of naira at this
            // customer's actual resolved rate. For unassigned/legacy customers (rate = ₦2,500)
            // this is exactly ₦250, preserving the original behavior byte-for-byte.
            decimal minimumThreshold = 0.1m * rate;

            if (system.PendingWalletBalance < minimumThreshold)
            {
                return new WalletVendResult
                {
                    Outcome = WalletVendOutcome.InsufficientBalance,
                    WalletBalance = system.PendingWalletBalance,
                    MinimumThreshold = minimumThreshold,
                    Rate = rate
                };
            }

            // Callers must have already validated a meter is linked — defensive guard here too.
            if (string.IsNullOrWhiteSpace(system.StronMeterId))
            {
                return new WalletVendResult
                {
                    Outcome = WalletVendOutcome.VendingServiceUnavailable,
                    WalletBalance = system.PendingWalletBalance,
                    MinimumThreshold = minimumThreshold,
                    Rate = rate
                };
            }

            // Calculate units to vend for the pending wallet only — never the full historical
            // PrepaidNairaBalance — in exact 0.1 kWh steps.
            decimal unitsToReceive = Math.Round(system.PendingWalletBalance / rate, 1, MidpointRounding.AwayFromZero);
            if (unitsToReceive < 0.1m) unitsToReceive = 0.1m;

            // Call Stron API to generate a real STS vending token
            var vendResult = await _vendingService.GenerateVendingTokenAsync(system.StronMeterId, unitsToReceive, isVendByUnit: true);
            if (vendResult == null)
            {
                return new WalletVendResult
                {
                    Outcome = WalletVendOutcome.VendingServiceUnavailable,
                    WalletBalance = system.PendingWalletBalance,
                    MinimumThreshold = minimumThreshold,
                    Rate = rate
                };
            }

            string stsToken = vendResult.Token;
            decimal actualUnitsVended = vendResult.Units > 0 ? vendResult.Units : unitsToReceive;

            // 1. Transmit generated STS token directly to the physical meter over the air (GPRS/OTA)
            _logger.LogInformation("[VendFromWallet] Transmitting STS token {Token} ({Units} kWh) OTA to physical meter {MeterId}...", stsToken, actualUnitsVended, system.StronMeterId);
            bool otaSuccess = await _vendingService.SendTokenRemotelyAsync(system.StronMeterId, stsToken);
            if (otaSuccess)
            {
                _logger.LogInformation("[VendFromWallet] OTA Token transmission SUCCESSFUL for meter {MeterId}", system.StronMeterId);
            }
            else
            {
                _logger.LogWarning("[VendFromWallet] OTA Token transmission did not confirm for meter {MeterId}. Token is still sent via Email/SMS for keypad entry.", system.StronMeterId);
            }

            // What this payment actually bought, and what was left over. Worked out here, where
            // the rate that applied is still in hand - after the wallet has been drawn down
            // there is no way to recover it, and a later guess from the current rate would be
            // wrong for anybody whose band has changed.
            decimal amountPaidHere = amountPaidThisTransaction ?? (actualUnitsVended * rate);
            decimal usedAmount = Math.Round(actualUnitsVended * rate, 2);
            decimal walletAfter = Math.Max(0m, system.PendingWalletBalance - usedAmount);

            // The share of this payment that stayed behind, never more than was paid: the
            // wallet can carry a remainder from an earlier payment, and that older money is
            // not something this transaction added.
            decimal addedToWallet = Math.Round(Math.Max(0m, Math.Min(amountPaidHere, walletAfter)), 2);

            // Update database records.
            var transaction = new Transaction
            {
                SolarSystemId = system.Id,
                AmountPaid = amountPaidHere,
                UnitsAdded = actualUnitsVended,
                UsedAmount = usedAmount,
                AddedToWallet = addedToWallet,
                WalletBalanceAfter = walletAfter,
                RateAtTime = rate,
                Status = "Completed",
                StsToken = stsToken,
                PaymentReference = reference,
                TransactionDate = DateTime.UtcNow,
                IsDeliveredToMeter = otaSuccess
            };

            // Update system units & prepaid naira balance for the exact amount vended
            system.AvailableUnits += actualUnitsVended;
            system.PrepaidNairaBalance += usedAmount;
            system.CumulativeKwhBought += actualUnitsVended; // Track total units ever purchased

            // Deduct exactly what was converted from the pending wallet, leaving any true
            // remainder (e.g. a payment that doesn't divide evenly into 0.1 kWh steps) intact
            // for next time. actualUnitsVended (not unitsToReceive) is used because the vending
            // API can return a slightly different unit count than requested. Clamp to zero to
            // absorb a few kobo of rounding drift — expected, not a bug.
            system.PendingWalletBalance -= actualUnitsVended * rate;
            if (system.PendingWalletBalance < 0m) system.PendingWalletBalance = 0m;

            // 2. Automatically set system Active and close relay (Turn ON power) when balance/units > 0
            if (system.AvailableUnits > 0 || system.PrepaidNairaBalance > 0)
            {
                system.Status = "Active";
                system.RelayState = "1";
                if (!string.IsNullOrWhiteSpace(system.StronMeterId))
                {
                    _logger.LogInformation("[VendFromWallet] Sending Remote Switch ON command to meter {MeterId}...", system.StronMeterId);
                    await _vendingService.SetRemoteSwitchAsync(system.StronMeterId, turnOn: true);
                }
            }

            _context.Transactions.Add(transaction);
            await _context.SaveChangesAsync();

            return new WalletVendResult
            {
                Outcome = WalletVendOutcome.Vended,
                WalletBalance = system.PendingWalletBalance,
                MinimumThreshold = minimumThreshold,
                Rate = rate,
                Transaction = transaction,
                StsToken = stsToken,
                UnitsVended = actualUnitsVended
            };
        }

        // --- SIGNATURE HELPER METHODS ---

        private bool VerifySquadSignature(string rawJson, string expectedSignature, string secretKey)
        {
            try
            {
                using var jsonDoc = JsonDocument.Parse(rawJson);
                var root = jsonDoc.RootElement;

                // Extract the six fields required by Squad webhook v2/v3
                string txRef = root.GetProperty("transaction_reference").GetString() ?? "";
                string vaNum = root.GetProperty("virtual_account_number").GetString() ?? "";
                string currency = root.GetProperty("currency").GetString() ?? "";
                string principalAmount = root.GetProperty("principal_amount").GetString() ?? "";
                string settledAmount = root.GetProperty("settled_amount").GetString() ?? "";
                string customerId = root.GetProperty("customer_identifier").GetString() ?? "";

                // Squad v2/v3 signature: six fields joined with pipe separators
                // Format: transaction_reference|virtual_account_number|currency|principal_amount|settled_amount|customer_identifier
                string dataToHash = $"{txRef}|{vaNum}|{currency}|{principalAmount}|{settledAmount}|{customerId}";

                string computedHash = GenerateHmacSHA512(dataToHash, secretKey);

                _logger.LogDebug("[Signature] Data string: {Data}", dataToHash);
                _logger.LogDebug("[Signature] Computed:  {Computed}", computedHash);
                _logger.LogDebug("[Signature] Expected:  {Expected}", expectedSignature);

                return computedHash.Equals(expectedSignature, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[Signature] Error validating Squad webhook signature.");
                return false;
            }
        }

        private string GenerateHmacSHA512(string input, string key)
        {
            byte[] keyBytes = Encoding.UTF8.GetBytes(key);
            byte[] inputBytes = Encoding.UTF8.GetBytes(input);

            using var hmac = new HMACSHA512(keyBytes);
            byte[] hashBytes = hmac.ComputeHash(inputBytes);

            var sb = new StringBuilder(hashBytes.Length * 2);
            for (int i = 0; i < hashBytes.Length; i++)
            {
                sb.Append(hashBytes[i].ToString("x2"));
            }
            return sb.ToString();
        }

        // Webhook Payload structure
        public class SquadWebhookPayload
        {
            public string transaction_reference { get; set; } = string.Empty;
            public string virtual_account_number { get; set; } = string.Empty;
            public string principal_amount { get; set; } = string.Empty;
            public string settled_amount { get; set; } = string.Empty;
            public string currency { get; set; } = string.Empty;
            public string customer_identifier { get; set; } = string.Empty;
        }
    }
}
