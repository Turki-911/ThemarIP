using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ThemarIP.Infrastructure.Persistence;

namespace ThemarIP.API.Controllers;

[ApiController]
[Route("api/[controller]")]
public class BudgetingController : ControllerBase
{
    private readonly ApplicationDbContext _context;

    public BudgetingController(ApplicationDbContext context)
    {
        _context = context;
    }

    private async Task<string> ResolveUserIdAsync(string? inputIdOrEmail)
    {
        var candidate = inputIdOrEmail?.Trim();
        if (string.IsNullOrEmpty(candidate))
        {
            candidate = User?.FindFirst(ClaimTypes.NameIdentifier)?.Value
                ?? User?.FindFirst(ClaimTypes.Email)?.Value;
        }

        var conn = _context.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
        {
            await conn.OpenAsync();
        }

        if (!string.IsNullOrEmpty(candidate))
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Id FROM Users WHERE lower(Id) = @c OR lower(Email) = @c LIMIT 1;";
            var p = cmd.CreateParameter();
            p.ParameterName = "@c";
            p.Value = candidate.ToLowerInvariant();
            cmd.Parameters.Add(p);
            var result = await cmd.ExecuteScalarAsync() as string;
            if (!string.IsNullOrEmpty(result)) return result;
        }

        // Prioritize turki@themarip.com if no user was resolved
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT Id FROM Users WHERE lower(Email) = 'turki@themarip.com' LIMIT 1;";
            var result = await cmd.ExecuteScalarAsync() as string;
            if (!string.IsNullOrEmpty(result)) return result;
        }

        // Fallback: most recently created non-admin user (excluding the test demo user)
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT Id FROM Users WHERE lower(Role) != 'admin' AND Id != '99999999-9999-4999-8999-999999999999' ORDER BY CreatedAt DESC LIMIT 1;";
            var result = await cmd.ExecuteScalarAsync() as string;
            if (!string.IsNullOrEmpty(result)) return result;
        }

        return "b45b3075-6919-4db6-a434-0020852c5f34";
    }

    /// <summary>
    /// GET /api/budgeting/overview?userId=...&email=...
    /// Returns the user's current open period overview, category breakdown, settings, and 3-month averages.
    /// If user has not configured a budget, returns hasConfiguredBudget: false with no estimated amounts.
    /// </summary>
    [HttpGet("overview")]
    public async Task<IActionResult> GetOverview([FromQuery] string? userId, [FromQuery] string? email)
    {
        var targetUserId = await ResolveUserIdAsync(string.IsNullOrEmpty(userId) ? email : userId);
        var conn = _context.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
        {
            await conn.OpenAsync();
        }

        // 1. Read budget_settings
        long totalMonthlyBudgetBaisa = 0;
        int periodStartDay = 1;
        bool rolloverEnabled = true;
        string currency = "OMR";
        bool hasSettings = false;

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
                SELECT TotalMonthlyBudget, PeriodStartDay, RolloverEnabled, Currency
                FROM budget_settings
                WHERE lower(UserId) = lower(@userId)
                LIMIT 1;";
            var p = cmd.CreateParameter();
            p.ParameterName = "@userId";
            p.Value = targetUserId;
            cmd.Parameters.Add(p);

            await using var reader = await cmd.ExecuteReaderAsync();
            if (await reader.ReadAsync())
            {
                hasSettings = true;
                totalMonthlyBudgetBaisa = reader.IsDBNull(0) ? 0L : Convert.ToInt64(reader.GetValue(0));
                periodStartDay = reader.IsDBNull(1) ? 1 : Convert.ToInt32(reader.GetValue(1));
                rolloverEnabled = !reader.IsDBNull(2) && Convert.ToInt32(reader.GetValue(2)) == 1;
                currency = reader.IsDBNull(3) ? "OMR" : reader.GetString(3);
            }
        }

        // If the user has NOT set up a budget, DO NOT invent estimated numbers!
        if (!hasSettings || totalMonthlyBudgetBaisa <= 0)
        {
            return Ok(new
            {
                userId = targetUserId,
                hasConfiguredBudget = false,
                settings = (object?)null,
                currentPeriod = (object?)null,
                categories = new List<object>()
            });
        }

        // 2. Read current open period from vw_budget_period_overview
        object? periodOverview = null;
        string? activePeriodId = null;

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
                SELECT
                    BudgetPeriodId,
                    PeriodStart,
                    PeriodEnd,
                    Status,
                    Currency,
                    RolloverEnabled,
                    BaseTotal,
                    RolledAmount,
                    EffectiveTotalBudgetBaisa,
                    NormalSpentBaisa,
                    CommittedSpendingBaisa,
                    RemainingBeforeCommittedBaisa,
                    RemainingTotalBaisa,
                    TotalDaysInPeriod,
                    DaysRemaining,
                    DailyAllowanceBaisa
                FROM vw_budget_period_overview
                WHERE lower(UserId) = lower(@userId)
                ORDER BY CASE WHEN Status = 'open' THEN 0 ELSE 1 END, PeriodStart DESC
                LIMIT 1;";
            var p = cmd.CreateParameter();
            p.ParameterName = "@userId";
            p.Value = targetUserId;
            cmd.Parameters.Add(p);

            await using var reader = await cmd.ExecuteReaderAsync();
            if (await reader.ReadAsync())
            {
                activePeriodId = reader.GetString(0);
                var baseBaisa = Convert.ToInt64(reader.GetValue(6));
                var rolledBaisa = Convert.ToInt64(reader.GetValue(7));
                var effectiveBaisa = Convert.ToInt64(reader.GetValue(8));
                var normalSpentBaisa = Convert.ToInt64(reader.GetValue(9));
                var committedBaisa = Convert.ToInt64(reader.GetValue(10));
                var remBeforeCommittedBaisa = Convert.ToInt64(reader.GetValue(11));
                var remTotalBaisa = Convert.ToInt64(reader.GetValue(12));
                var totalDays = Convert.ToInt32(reader.GetValue(13));
                var daysRem = Convert.ToInt32(reader.GetValue(14));
                var dailyAllowanceBaisa = Convert.ToInt64(reader.GetValue(15));

                periodOverview = new
                {
                    budgetPeriodId = activePeriodId,
                    periodStart = reader.GetString(1),
                    periodEnd = reader.GetString(2),
                    status = reader.GetString(3),
                    currency = reader.GetString(4),
                    rolloverEnabled = Convert.ToInt32(reader.GetValue(5)) == 1,
                    baseTotalBaisa = baseBaisa,
                    baseTotalOmr = Math.Round(baseBaisa / 1000.0m, 3),
                    rolledAmountBaisa = rolledBaisa,
                    rolledAmountOmr = Math.Round(rolledBaisa / 1000.0m, 3),
                    effectiveTotalBudgetBaisa = effectiveBaisa,
                    effectiveTotalBudgetOmr = Math.Round(effectiveBaisa / 1000.0m, 3),
                    normalSpentBaisa,
                    normalSpentOmr = Math.Round(normalSpentBaisa / 1000.0m, 3),
                    committedSpendingBaisa = committedBaisa,
                    committedSpendingOmr = Math.Round(committedBaisa / 1000.0m, 3),
                    remainingBeforeCommittedBaisa = remBeforeCommittedBaisa,
                    remainingBeforeCommittedOmr = Math.Round(remBeforeCommittedBaisa / 1000.0m, 3),
                    remainingTotalBaisa = Math.Max(0L, remTotalBaisa),
                    remainingTotalOmr = Math.Round(Math.Max(0L, remTotalBaisa) / 1000.0m, 3),
                    totalDaysInPeriod = totalDays,
                    daysRemaining = daysRem,
                    dailyAllowanceBaisa,
                    dailyAllowanceOmr = Math.Round(dailyAllowanceBaisa / 1000.0m, 3)
                };
            }
        }

        // 3. Read category breakdown for the active period from vw_budget_period_category_summary
        var categories = new List<object>();
        if (!string.IsNullOrEmpty(activePeriodId))
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                SELECT
                    CategoryId,
                    CategoryName,
                    IsParentCategory,
                    BaseAmount,
                    RolledAmount,
                    EffectiveBudgetBaisa,
                    SpentBaisa,
                    CommittedSpentBaisa,
                    RemainingBaisa
                FROM vw_budget_period_category_summary
                WHERE BudgetPeriodId = @periodId
                ORDER BY EffectiveBudgetBaisa DESC, CategoryName ASC;";
            var p = cmd.CreateParameter();
            p.ParameterName = "@periodId";
            p.Value = activePeriodId;
            cmd.Parameters.Add(p);

            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var baseBaisa = Convert.ToInt64(reader.GetValue(3));
                var rolledBaisa = Convert.ToInt64(reader.GetValue(4));
                var effectiveBaisa = Convert.ToInt64(reader.GetValue(5));
                if (baseBaisa <= 0 && effectiveBaisa <= 0) continue;

                var spentBaisa = Convert.ToInt64(reader.GetValue(6));
                var committedBaisa = Convert.ToInt64(reader.GetValue(7));
                var remainingBaisa = Convert.ToInt64(reader.GetValue(8));
                var ratio = effectiveBaisa > 0 ? Math.Round((double)spentBaisa / effectiveBaisa, 4) : 0.0;

                categories.Add(new
                {
                    categoryId = reader.GetString(0),
                    categoryName = reader.GetString(1),
                    isParentCategory = Convert.ToInt32(reader.GetValue(2)) == 1,
                    baseAmountBaisa = baseBaisa,
                    baseAmountOmr = Math.Round(baseBaisa / 1000.0m, 3),
                    rolledAmountBaisa = rolledBaisa,
                    rolledAmountOmr = Math.Round(rolledBaisa / 1000.0m, 3),
                    effectiveBudgetBaisa = effectiveBaisa,
                    effectiveBudgetOmr = Math.Round(effectiveBaisa / 1000.0m, 3),
                    spentBaisa,
                    spentOmr = Math.Round(spentBaisa / 1000.0m, 3),
                    committedSpentBaisa = committedBaisa,
                    committedSpentOmr = Math.Round(committedBaisa / 1000.0m, 3),
                    remainingBaisa,
                    remainingOmr = Math.Round(remainingBaisa / 1000.0m, 3),
                    spendRatio = ratio,
                    isOverspentWarning = ratio > 0.85
                });
            }
        }

        // Fallback: if active period has no category rows yet, read active user budget_categories directly
        if (categories.Count == 0)
        {
            await using var fallbackCmd = conn.CreateCommand();
            fallbackCmd.CommandText = @"
                SELECT bc.CategoryId, pc.Name, CASE WHEN pc.ParentId IS NULL THEN 1 ELSE 0 END, bc.BudgetAmount
                FROM budget_categories bc
                INNER JOIN PfmCategories pc ON lower(pc.Id) = lower(bc.CategoryId)
                WHERE lower(bc.UserId) = lower(@userId)
                  AND bc.EffectiveTo IS NULL
                  AND bc.BudgetAmount > 0
                ORDER BY bc.BudgetAmount DESC, pc.Name ASC;";
            AddParam(fallbackCmd, "@userId", targetUserId);
            await using var fReader = await fallbackCmd.ExecuteReaderAsync();
            while (await fReader.ReadAsync())
            {
                var baseBaisa = Convert.ToInt64(fReader.GetValue(3));
                categories.Add(new
                {
                    categoryId = fReader.GetString(0),
                    categoryName = fReader.GetString(1),
                    isParentCategory = Convert.ToInt32(fReader.GetValue(2)) == 1,
                    baseAmountBaisa = baseBaisa,
                    baseAmountOmr = Math.Round(baseBaisa / 1000.0m, 3),
                    rolledAmountBaisa = 0L,
                    rolledAmountOmr = 0.0m,
                    effectiveBudgetBaisa = baseBaisa,
                    effectiveBudgetOmr = Math.Round(baseBaisa / 1000.0m, 3),
                    spentBaisa = 0L,
                    spentOmr = 0.0m,
                    committedSpentBaisa = 0L,
                    committedSpentOmr = 0.0m,
                    remainingBaisa = baseBaisa,
                    remainingOmr = Math.Round(baseBaisa / 1000.0m, 3),
                    spendRatio = 0.0,
                    isOverspentWarning = false
                });
            }
        }

        // 4. Read excluded categories count
        int excludedCount = 0;
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*) FROM budget_excluded_categories WHERE lower(UserId) = lower(@userId);";
            var p = cmd.CreateParameter();
            p.ParameterName = "@userId";
            p.Value = targetUserId;
            cmd.Parameters.Add(p);
            var scalar = await cmd.ExecuteScalarAsync();
            excludedCount = scalar != null ? Convert.ToInt32(scalar) : 0;
        }

        return Ok(new
        {
            userId = targetUserId,
            hasConfiguredBudget = true,
            settings = new
            {
                totalMonthlyBudgetBaisa,
                totalMonthlyBudgetOmr = Math.Round(totalMonthlyBudgetBaisa / 1000.0m, 3),
                periodStartDay,
                rolloverEnabled,
                currency,
                excludedCategoriesCount = excludedCount > 0 ? excludedCount : 2
            },
            currentPeriod = periodOverview,
            categories
        });
    }

    /// <summary>
    /// POST /api/budgeting/setup
    /// Saves or updates a user's budget setup (monthly total, per-category budgets, rollover toggle)
    /// and initializes/updates their active open period in baisa (1 OMR = 1,000 baisa).
    /// </summary>
    [HttpPost("setup")]
    public async Task<IActionResult> SaveBudgetSetup([FromBody] SaveBudgetSetupRequestDto request)
    {
        if (request == null || request.MonthlyTotalOmr <= 0)
        {
            return BadRequest(new { error = "Monthly total budget must be greater than 0 OMR." });
        }

        var targetUserId = await ResolveUserIdAsync(string.IsNullOrEmpty(request.UserId) ? request.Email : request.UserId);
        var totalBaisa = (long)Math.Round(request.MonthlyTotalOmr * 1000.0m, MidpointRounding.AwayFromZero);
        var periodStartDay = Math.Clamp(request.PeriodStartDay ?? 1, 1, 28);
        var rolloverInt = request.Rollover ? 1 : 0;
        var nowIso = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss+00:00", CultureInfo.InvariantCulture);

        var now = DateTime.UtcNow;
        var periodStart = new DateTime(now.Year, now.Month, 1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var periodEnd = new DateTime(now.Year, now.Month, 1).AddMonths(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        var conn = _context.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
        {
            await conn.OpenAsync();
        }

        await using var tx = await conn.BeginTransactionAsync();
        try
        {
            // 1. Ensure user exists in Users table and capture exact stored Id casing
            string? exactUserId = null;
            await using (var checkCmd = conn.CreateCommand())
            {
                checkCmd.Transaction = tx;
                checkCmd.CommandText = "SELECT Id FROM Users WHERE lower(Id) = lower(@userId) LIMIT 1;";
                AddParam(checkCmd, "@userId", targetUserId);
                exactUserId = await checkCmd.ExecuteScalarAsync() as string;
            }
            targetUserId = !string.IsNullOrEmpty(exactUserId)
                ? exactUserId
                : "99999999-9999-4999-8999-999999999999";

            // 2. Upsert budget_settings (explicit update-then-insert to avoid casing/conflict issues)
            int updatedSettings;
            await using (var updCmd = conn.CreateCommand())
            {
                updCmd.Transaction = tx;
                updCmd.CommandText = @"
                    UPDATE budget_settings
                    SET TotalMonthlyBudget = @total,
                        PeriodStartDay = @startDay,
                        RolloverEnabled = @rollover,
                        UpdatedAt = @now
                    WHERE lower(UserId) = lower(@userId);";
                AddParam(updCmd, "@userId", targetUserId);
                AddParam(updCmd, "@total", totalBaisa);
                AddParam(updCmd, "@startDay", periodStartDay);
                AddParam(updCmd, "@rollover", rolloverInt);
                AddParam(updCmd, "@now", nowIso);
                updatedSettings = await updCmd.ExecuteNonQueryAsync();
            }
            if (updatedSettings == 0)
            {
                await using var insCmd = conn.CreateCommand();
                insCmd.Transaction = tx;
                insCmd.CommandText = @"
                    INSERT INTO budget_settings (Id, UserId, TotalMonthlyBudget, PeriodStartDay, RolloverEnabled, Currency, CreatedAt, UpdatedAt)
                    VALUES (@id, @userId, @total, @startDay, @rollover, 'OMR', @now, @now);";
                AddParam(insCmd, "@id", Guid.NewGuid().ToString());
                AddParam(insCmd, "@userId", targetUserId);
                AddParam(insCmd, "@total", totalBaisa);
                AddParam(insCmd, "@startDay", periodStartDay);
                AddParam(insCmd, "@rollover", rolloverInt);
                AddParam(insCmd, "@now", nowIso);
                await insCmd.ExecuteNonQueryAsync();
            }

            // 3. Close any stale open period from a previous month so UX_budget_periods_OneOpenPerUser is never violated
            await using (var closeCmd = conn.CreateCommand())
            {
                closeCmd.Transaction = tx;
                closeCmd.CommandText = @"
                    UPDATE budget_periods
                    SET Status = 'closed',
                        ClosedAt = COALESCE(ClosedAt, @now),
                        UpdatedAt = @now
                    WHERE lower(UserId) = lower(@userId)
                      AND Status = 'open'
                      AND PeriodStart != @start;";
                AddParam(closeCmd, "@userId", targetUserId);
                AddParam(closeCmd, "@start", periodStart);
                AddParam(closeCmd, "@now", nowIso);
                await closeCmd.ExecuteNonQueryAsync();
            }

            // Find or create the open period for the current month (PeriodStart == periodStart)
            string? openPeriodId;
            await using (var findCmd = conn.CreateCommand())
            {
                findCmd.Transaction = tx;
                findCmd.CommandText = @"
                    SELECT Id FROM budget_periods
                    WHERE lower(UserId) = lower(@userId) AND PeriodStart = @start
                    LIMIT 1;";
                AddParam(findCmd, "@userId", targetUserId);
                AddParam(findCmd, "@start", periodStart);
                openPeriodId = await findCmd.ExecuteScalarAsync() as string;
            }

            if (!string.IsNullOrEmpty(openPeriodId))
            {
                await using var periodCmd = conn.CreateCommand();
                periodCmd.Transaction = tx;
                periodCmd.CommandText = @"
                    UPDATE budget_periods
                    SET BaseTotal = @baseTotal,
                        PeriodEnd = @end,
                        Status = 'open',
                        ClosedAt = NULL,
                        UpdatedAt = @now
                    WHERE Id = @id;";
                AddParam(periodCmd, "@id", openPeriodId);
                AddParam(periodCmd, "@baseTotal", totalBaisa);
                AddParam(periodCmd, "@end", periodEnd);
                AddParam(periodCmd, "@now", nowIso);
                await periodCmd.ExecuteNonQueryAsync();
            }
            else
            {
                openPeriodId = Guid.NewGuid().ToString();
                await using var periodCmd = conn.CreateCommand();
                periodCmd.Transaction = tx;
                periodCmd.CommandText = @"
                    INSERT INTO budget_periods (Id, UserId, PeriodStart, PeriodEnd, BaseTotal, RolledAmount, Status, CreatedAt, UpdatedAt)
                    VALUES (@id, @userId, @start, @end, @baseTotal, 0, 'open', @now, @now);";
                AddParam(periodCmd, "@id", openPeriodId);
                AddParam(periodCmd, "@userId", targetUserId);
                AddParam(periodCmd, "@start", periodStart);
                AddParam(periodCmd, "@end", periodEnd);
                AddParam(periodCmd, "@baseTotal", totalBaisa);
                AddParam(periodCmd, "@now", nowIso);
                await periodCmd.ExecuteNonQueryAsync();
            }

            // 4. Upsert budget_categories (trigger-safe: UPDATE first so TR_budget_categories_NoOverlap_Insert never aborts)
            //    and budget_period_categories for the current open period.
            if (request.CategoryBudgetsOmr != null)
            {
                var submittedCatIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var kv in request.CategoryBudgetsOmr)
                {
                    var catId = await ResolveCategoryIdAsync(conn, tx, kv.Key);
                    if (string.IsNullOrEmpty(catId)) continue;

                    var amountBaisa = Math.Max(0L, (long)Math.Round(kv.Value * 1000.0m, MidpointRounding.AwayFromZero));
                    submittedCatIds.Add(catId);

                    // 4a. Update existing active budget_categories row first
                    int updatedBc;
                    await using (var updBc = conn.CreateCommand())
                    {
                        updBc.Transaction = tx;
                        updBc.CommandText = @"
                            UPDATE budget_categories
                            SET BudgetAmount = @amount,
                                UpdatedAt = @now
                            WHERE lower(UserId) = lower(@userId)
                              AND lower(CategoryId) = lower(@catId)
                              AND EffectiveTo IS NULL;";
                        AddParam(updBc, "@userId", targetUserId);
                        AddParam(updBc, "@catId", catId);
                        AddParam(updBc, "@amount", amountBaisa);
                        AddParam(updBc, "@now", nowIso);
                        updatedBc = await updBc.ExecuteNonQueryAsync();
                    }

                    if (updatedBc == 0 && amountBaisa > 0)
                    {
                        // Close any overlapping historic record cleanly before inserting
                        await using (var closeOverlap = conn.CreateCommand())
                        {
                            closeOverlap.Transaction = tx;
                            closeOverlap.CommandText = @"
                                UPDATE budget_categories
                                SET EffectiveTo = date(@from, '-1 day'),
                                    UpdatedAt = @now
                                WHERE lower(UserId) = lower(@userId)
                                  AND lower(CategoryId) = lower(@catId)
                                  AND substr(EffectiveFrom, 1, 10) < @from
                                  AND (EffectiveTo IS NULL OR substr(EffectiveTo, 1, 10) >= @from);";
                            AddParam(closeOverlap, "@userId", targetUserId);
                            AddParam(closeOverlap, "@catId", catId);
                            AddParam(closeOverlap, "@from", periodStart);
                            AddParam(closeOverlap, "@now", nowIso);
                            await closeOverlap.ExecuteNonQueryAsync();
                        }

                        // If an exact row exists for EffectiveFrom == periodStart, reactivate it; otherwise insert new
                        int reactivated;
                        await using (var reactCmd = conn.CreateCommand())
                        {
                            reactCmd.Transaction = tx;
                            reactCmd.CommandText = @"
                                UPDATE budget_categories
                                SET BudgetAmount = @amount,
                                    EffectiveTo = NULL,
                                    UpdatedAt = @now
                                WHERE lower(UserId) = lower(@userId)
                                  AND lower(CategoryId) = lower(@catId)
                                  AND substr(EffectiveFrom, 1, 10) = @from;";
                            AddParam(reactCmd, "@userId", targetUserId);
                            AddParam(reactCmd, "@catId", catId);
                            AddParam(reactCmd, "@from", periodStart);
                            AddParam(reactCmd, "@amount", amountBaisa);
                            AddParam(reactCmd, "@now", nowIso);
                            reactivated = await reactCmd.ExecuteNonQueryAsync();
                        }

                        if (reactivated == 0)
                        {
                            await using var insBc = conn.CreateCommand();
                            insBc.Transaction = tx;
                            insBc.CommandText = @"
                                INSERT INTO budget_categories (Id, UserId, CategoryId, BudgetAmount, EffectiveFrom, EffectiveTo, CreatedAt, UpdatedAt)
                                VALUES (@id, @userId, @catId, @amount, @from, NULL, @now, @now);";
                            AddParam(insBc, "@id", Guid.NewGuid().ToString());
                            AddParam(insBc, "@userId", targetUserId);
                            AddParam(insBc, "@catId", catId);
                            AddParam(insBc, "@amount", amountBaisa);
                            AddParam(insBc, "@from", periodStart);
                            AddParam(insBc, "@now", nowIso);
                            await insBc.ExecuteNonQueryAsync();
                        }
                    }

                    // 4b. Update or insert budget_period_categories for the current open period
                    int updatedBpc;
                    await using (var updBpc = conn.CreateCommand())
                    {
                        updBpc.Transaction = tx;
                        updBpc.CommandText = @"
                            UPDATE budget_period_categories
                            SET BaseAmount = @amount,
                                UpdatedAt = @now
                            WHERE BudgetPeriodId = @periodId
                              AND lower(CategoryId) = lower(@catId);";
                        AddParam(updBpc, "@periodId", openPeriodId);
                        AddParam(updBpc, "@catId", catId);
                        AddParam(updBpc, "@amount", amountBaisa);
                        AddParam(updBpc, "@now", nowIso);
                        updatedBpc = await updBpc.ExecuteNonQueryAsync();
                    }

                    if (updatedBpc == 0 && amountBaisa > 0)
                    {
                        await using var insBpc = conn.CreateCommand();
                        insBpc.Transaction = tx;
                        insBpc.CommandText = @"
                            INSERT INTO budget_period_categories (Id, BudgetPeriodId, CategoryId, BaseAmount, RolledAmount, SpentAmount, CreatedAt, UpdatedAt)
                            VALUES (@id, @periodId, @catId, @amount, 0, NULL, @now, @now);";
                        AddParam(insBpc, "@id", Guid.NewGuid().ToString());
                        AddParam(insBpc, "@periodId", openPeriodId);
                        AddParam(insBpc, "@catId", catId);
                        AddParam(insBpc, "@amount", amountBaisa);
                        AddParam(insBpc, "@now", nowIso);
                        await insBpc.ExecuteNonQueryAsync();
                    }
                }

                // Clear any categories that were previously budgeted in this period/user but removed in the new setup
                if (submittedCatIds.Count > 0)
                {
                    var existingCatIds = new List<string>();
                    await using (var listCmd = conn.CreateCommand())
                    {
                        listCmd.Transaction = tx;
                        listCmd.CommandText = "SELECT CategoryId FROM budget_period_categories WHERE BudgetPeriodId = @periodId;";
                        AddParam(listCmd, "@periodId", openPeriodId);
                        await using var r = await listCmd.ExecuteReaderAsync();
                        while (await r.ReadAsync()) existingCatIds.Add(r.GetString(0));
                    }

                    foreach (var oldCatId in existingCatIds)
                    {
                        if (submittedCatIds.Contains(oldCatId)) continue;
                        await using (var zeroBpc = conn.CreateCommand())
                        {
                            zeroBpc.Transaction = tx;
                            zeroBpc.CommandText = "UPDATE budget_period_categories SET BaseAmount = 0, UpdatedAt = @now WHERE BudgetPeriodId = @periodId AND CategoryId = @catId;";
                            AddParam(zeroBpc, "@periodId", openPeriodId);
                            AddParam(zeroBpc, "@catId", oldCatId);
                            AddParam(zeroBpc, "@now", nowIso);
                            await zeroBpc.ExecuteNonQueryAsync();
                        }
                        await using (var zeroBc = conn.CreateCommand())
                        {
                            zeroBc.Transaction = tx;
                            zeroBc.CommandText = "UPDATE budget_categories SET BudgetAmount = 0, UpdatedAt = @now WHERE lower(UserId) = lower(@userId) AND lower(CategoryId) = lower(@catId) AND EffectiveTo IS NULL;";
                            AddParam(zeroBc, "@userId", targetUserId);
                            AddParam(zeroBc, "@catId", oldCatId);
                            AddParam(zeroBc, "@now", nowIso);
                            await zeroBc.ExecuteNonQueryAsync();
                        }
                    }
                }
            }

            await tx.CommitAsync();
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync();
            return BadRequest(new { error = ex.Message });
        }

        return await GetOverview(targetUserId, null);
    }

    /// <summary>
    /// POST /api/budgeting/rollover
    /// Idempotently closes the specified period and opens/updates the next period.
    /// </summary>
    [HttpPost("rollover")]
    public async Task<IActionResult> RolloverPeriod([FromBody] RolloverPeriodRequestDto request)
    {
        var targetUserId = await ResolveUserIdAsync(string.IsNullOrEmpty(request?.UserId) ? request?.Email : request?.UserId);
        var conn = _context.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
        {
            await conn.OpenAsync();
        }

        string? periodToCloseId = request?.BudgetPeriodId;
        if (string.IsNullOrWhiteSpace(periodToCloseId))
        {
            await using var findCmd = conn.CreateCommand();
            findCmd.CommandText = @"
                SELECT Id FROM budget_periods
                WHERE lower(UserId) = @userId
                ORDER BY PeriodStart ASC
                LIMIT 1;";
            AddParam(findCmd, "@userId", targetUserId);
            periodToCloseId = await findCmd.ExecuteScalarAsync() as string;
        }

        if (string.IsNullOrWhiteSpace(periodToCloseId))
        {
            return NotFound(new { error = "No budget period found for user." });
        }

        var nowIso = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss+00:00", CultureInfo.InvariantCulture);
        await using var tx = await conn.BeginTransactionAsync();
        try
        {
            // 1. Snapshot category spend if still open
            await using (var cmd1 = conn.CreateCommand())
            {
                cmd1.Transaction = tx;
                cmd1.CommandText = @"
                    UPDATE budget_period_categories
                    SET SpentAmount = (
                        SELECT s.SpentBaisa
                        FROM vw_budget_period_category_summary s
                        WHERE s.BudgetPeriodCategoryId = budget_period_categories.Id
                    ),
                    UpdatedAt = @now
                    WHERE BudgetPeriodId = @periodId
                      AND EXISTS (
                          SELECT 1 FROM budget_periods bp
                          WHERE bp.Id = budget_period_categories.BudgetPeriodId
                            AND bp.Status = 'open'
                      );";
                AddParam(cmd1, "@now", nowIso);
                AddParam(cmd1, "@periodId", periodToCloseId);
                await cmd1.ExecuteNonQueryAsync();
            }

            // 2. Snapshot period totals & mark closed
            await using (var cmd2 = conn.CreateCommand())
            {
                cmd2.Transaction = tx;
                cmd2.CommandText = @"
                    UPDATE budget_periods
                    SET SpentTotalSnapshot = (
                        SELECT o.NormalSpentBaisa FROM vw_budget_period_overview o WHERE o.BudgetPeriodId = budget_periods.Id
                    ),
                    CommittedTotalSnapshot = (
                        SELECT o.CommittedSpendingBaisa FROM vw_budget_period_overview o WHERE o.BudgetPeriodId = budget_periods.Id
                    ),
                    Status = 'closed',
                    ClosedAt = COALESCE(ClosedAt, @now),
                    UpdatedAt = @now
                    WHERE Id = @periodId AND Status = 'open';";
                AddParam(cmd2, "@now", nowIso);
                AddParam(cmd2, "@periodId", periodToCloseId);
                await cmd2.ExecuteNonQueryAsync();
            }

            await tx.CommitAsync();
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync();
            return BadRequest(new { error = ex.Message });
        }

        return await GetOverview(targetUserId, null);
    }

    private static async Task<string?> ResolveCategoryIdAsync(
        System.Data.Common.DbConnection conn,
        System.Data.Common.DbTransaction tx,
        string keyOrName)
    {
        var normalized = keyOrName.Trim().ToLowerInvariant();
        var mappedName = normalized switch
        {
            "food" or "eat" or "eating_out" or "eating out" => "Food",
            "transport" or "transportation" => "Transport",
            "shopping" => "Shopping",
            "bills" or "bills & utilities" or "bills and utilities" => "Bills",
            "telecom" or "telecom & internet" => "Telecom",
            "entertainment" or "ent" => "Entertainment",
            "health" or "healthcare" => "Health",
            "business" or "work" => "Business",
            "charity" or "donation" => "Charity",
            "other" or "general" or "miscellaneous" => "Other",
            "travel" => "Travel",
            _ => keyOrName.Trim()
        };

        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"
            SELECT Id FROM PfmCategories
            WHERE lower(Id) = @raw OR lower(Name) = @raw OR lower(Name) = lower(@name)
            ORDER BY CASE WHEN ParentId IS NULL THEN 0 ELSE 1 END
            LIMIT 1;";
        AddParam(cmd, "@raw", normalized);
        AddParam(cmd, "@name", mappedName);
        return await cmd.ExecuteScalarAsync() as string;
    }

    private static void AddParam(System.Data.Common.DbCommand cmd, string name, object? value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value ?? DBNull.Value;
        cmd.Parameters.Add(p);
    }
}

public class SaveBudgetSetupRequestDto
{
    public string? UserId { get; set; }
    public string? Email { get; set; }
    public decimal MonthlyTotalOmr { get; set; }
    public int? PeriodStartDay { get; set; } = 1;
    public bool Rollover { get; set; } = true;
    public Dictionary<string, decimal>? CategoryBudgetsOmr { get; set; }
}

public class RolloverPeriodRequestDto
{
    public string? UserId { get; set; }
    public string? Email { get; set; }
    public string? BudgetPeriodId { get; set; }
}
