# 4. Debugged Code – WarehouseX Scenario Review: Stability & Resilience Improvements

## Scenario Summary

WarehouseX reported three categories of runtime failures in the order processing service:

1. **Null reference errors** during order processing.
2. **Uncaught exceptions** causing application crashes.
3. **Edge cases** not handled properly.

The goal was to detect every instance of each category across the existing codebase and
apply targeted fixes without changing the optimised performance characteristics already
established in `07_AppOptimized.cs`.

---

## Approach

The existing `AppOptimized` class was used as the baseline. Each public method was
reviewed against three stability questions:

- Can any parameter be null, and is that guarded?
- Can any code path throw an unhandled exception that crashes the process?
- Are there edge-case inputs (empty lists, invalid ranges, missing records, nullable DB
  columns) that produce silent corruption or crashes?

All fixes were consolidated into `08_AppStable.cs`.

---

## Detected Issues and Applied Fixes

### Category S-1 – Null Reference Exceptions

| Location | Root Cause | Fix Applied |
|---|---|---|
| All public methods | No null guard on list/object parameters | `ArgumentNullException.ThrowIfNull()` at every entry point |
| `GetOrderWithCustomer` | Empty dictionary returned for a missing order — callers dereference keys that don't exist | Method now returns `null` (nullable tuple) for not-found orders |
| `ProcessOrders` | `reader.GetString()` called on a nullable `status`/`product` column | All DB column reads guarded with `reader.IsDBNull()` |
| `LoadProductCatalog` | `reader.GetString(2)` on the nullable `category` column | Replaced with `IsDBNull` check; null → `string.Empty` |
| `GenerateDailyReport` | `cmd.ExecuteScalar()!` — null-forgiving operator hides a potential NRE when no rows match | Replaced with explicit null coercion: `scalarResult is long l ? l : 0L` |
| `FindMatchingProducts` | Null `Name`/`Category` values from the catalog list not normalised | Both fields coerced to `string.Empty` when null |

---

### Category S-2 – Uncaught Exceptions

| Location | Root Cause | Fix Applied |
|---|---|---|
| `CreateSharedConnection` | `conn.Open()` failure leaves the connection object undisposed and re-throws a raw `SqliteException` from inside `Lazy<T>` | Wrapped in `try/catch`; connection disposed before rethrowing as `InvalidOperationException` with the DB path |
| All DB methods | `SqliteException` from connection loss, deadlock, or constraint violation propagates unhandled | Each method wraps DB work in `try { … } catch (SqliteException ex) { throw new InvalidOperationException(…, ex); }` |
| `ExportOrdersToCsv`, `LogEvents`, `GenerateDailyReport`, `SaveProcessedOrders` | `IOException` from permission errors, disk full, or locked files propagates unhandled | Each file-writing method wraps I/O in `try { … } catch (IOException ex) { throw new InvalidOperationException(…, ex); }` |

---

### Category S-3 – Edge Cases

| Location | Edge Case | Fix Applied |
|---|---|---|
| `CalculateOrderTotals`, `GetProductStock`, `ApplyBulkDiscount`, `CheckInventory`, `ExportOrdersToCsv`, `ProcessOrders` | Empty list → `IN ()` is invalid SQL → `SqliteException` | Early return of empty result before building the query |
| `ApplyBulkDiscount` | `discount < 0` increases prices; `discount >= 1.0` zeroes totals | `ArgumentOutOfRangeException` when discount ∉ [0.0, 1.0) |
| `CheckInventory` | Negative `requiredQty` is logically invalid | `ArgumentOutOfRangeException` when `requiredQty < 0` |
| `GetOrderWithCustomer` | Non-positive `orderId` can never exist | `ArgumentOutOfRangeException` when `orderId <= 0` |
| `GetOrderWithCustomer` | Order not found → empty dict returned, callers throw `KeyNotFoundException` | Returns `null` (nullable tuple); caller can check `is null` |
| `GenerateDailyReport` | Malformed date string passes to DB, producing an empty result with no explanation | `DateTime.TryParse` validates format before the DB call; `ArgumentException` on failure |
| `LogEvents` | Null entries within the list write blank log lines | Null entries skipped with `if (ev is null) continue` |
| `SaveProcessedOrders` | Entries with `OrderId <= 0` or null `Status` written as corrupt records | Invalid entries skipped; only structurally valid records archived |

---

## Result File

All fixes are implemented in [`08_AppStable.cs`](08_AppStable.cs).

The `RunBenchmark()` method in that file includes an edge-case probe section that
demonstrates each fixed scenario completing without an exception before the normal
performance benchmarks run.

---

## Outcome

| Metric | Before (`AppOptimized`) | After (`AppStable`) |
|---|---|---|
| Null-guarded entry points | 0 of 13 public methods | 13 of 13 public methods |
| DB exceptions caught | 0 of 13 methods | 13 of 13 methods |
| File I/O exceptions caught | 0 of 4 file-writing methods | 4 of 4 file-writing methods |
| Empty-list SQL guard | None — would produce invalid SQL | All 6 list-accepting methods guard against empty input |
| Invalid argument ranges | Not validated | `discount`, `requiredQty`, `orderId` all validated |
| Missing-record handling | Empty dict (silent, misleading) | `null` return with clear semantics |
| Nullable DB columns | `GetString()` called unconditionally | All nullable columns read through `IsDBNull()` |
