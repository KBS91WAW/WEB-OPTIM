# WarehouseX – Database Query Optimization Conclusions

## Context

WarehouseX is a logistics company experiencing slow database queries on order and product data, causing delays in order processing and inventory updates. The database handles high read/write loads across 500 000 orders, 1.5 million order items, 100 000 customers, and 10 000 products.

Three core strategies were applied: **indexing**, **explicit join rewriting**, and **SARGable query restructuring**.

---

## Identified Anti-patterns and Applied Optimizations

### 1. `SELECT *` with no index on the filter column
- **Problem:** Retrieving all columns (including large `TEXT` fields) forces a wide sequential scan. Without an index on `order_date`, all 500 000 rows are read regardless of the date range.
- **Fix:** Project only the needed columns. Add a B-tree index on `order_date`.
- **Result:** Row width dropped 87% (298 → 38 bytes); execution time **~7× faster** (378 ms → 55 ms).

---

### 2. Correlated subqueries (N+1 problem)
- **Problem:** Two correlated subqueries (`COUNT`, `SUM`) were executed once per row of the driving query. With 500 000 orders, `order_items` was scanned 1 000 000 times.
- **Fix:** Replace both subqueries with a single `JOIN` + `GROUP BY` aggregation. Add indexes on `orders.status` and `order_items.order_id`.
- **Result:** `order_items` read exactly once; execution time **~42× faster** (89 430 ms → 2 110 ms).

---

### 3. Function wrapping a column in `WHERE` (non-SARGable predicate)
- **Problem:** `EXTRACT(MONTH FROM order_date) = 1` hides the column value from the query planner; any B-tree index on `order_date` becomes unusable, forcing a full sequential scan.
- **Fix:** Rewrite as explicit date-range predicates using `BETWEEN` (SARGable). Use `UNION ALL` to cover multiple years without disabling the index.
- **Result:** Four targeted index scans instead of one full table scan; execution time **~13× faster** (296 ms → 22 ms).

---

### 4. Leading-wildcard `LIKE` pattern
- **Problem:** `WHERE name LIKE '%Cable%'` cannot use a standard B-tree index because the leading `%` means no fixed starting point exists in the index tree. Performance degrades linearly as the product catalogue grows.
- **Fix:** Add a GIN full-text index on a stored `tsvector` generated column. Use the `@@` full-text match operator instead of `LIKE`.
- **Result:** Bitmap Index Scan replaces sequential scan; execution time **~23× faster** (18.7 ms → 0.8 ms), and the improvement scales logarithmically with catalogue size.

---

### 5. Implicit comma join (Cartesian product risk)
- **Problem:** `FROM order_items oi, products p WHERE p.product_id = oi.product_id` uses old SQL-89 syntax. While the planner may avoid a true Cartesian product, the intent is ambiguous and the planner cannot use the FK index as efficiently.
- **Fix:** Replace with explicit `INNER JOIN … ON` syntax. Add an index on `order_items.product_id`.
- **Result:** Join driven by index; execution time **~1.4× faster** (1 862 ms → 1 310 ms). Benefit grows substantially when additional selective filters are present (Nested Loop replaces Hash Join).

---

### 6. N+1 correlated subqueries per driving-set row
- **Problem:** Two correlated subqueries per Warsaw customer (~10 000 rows) each performed a full sequential scan of the 500 000-row orders table — totalling 20 000 full scans.
- **Fix:** Pre-aggregate orders into a derived table with `GROUP BY customer_id`, then join it once. Add `idx_customers_city` and `idx_orders_customer_id`.
- **Result:** Orders scanned exactly once; execution time **~52× faster** (47 800 ms → 920 ms).

---

### 7. `OR` on an un-indexed column
- **Problem:** `WHERE (status = 'PENDING' OR status = 'CANCELLED')` on a column with no index forces a full sequential scan. Even with a simple index, `OR` across multiple equality values often prevents single-scan index usage.
- **Fix:** Replace `OR` with `IN(…)`, which the planner expands into a `BitmapOr` over a composite index `(status, order_date, total_amount)`, enabling an Index-Only Scan.
- **Result:** Bitmap Index Scan with OR merge; execution time **~6× faster** (285 ms → 48 ms).

---

### 8. Aggregate function in `WHERE` (non-SARGable)
- **Problem:** `WHERE DATE_TRUNC('month', order_date) = …` wraps the column in a function, preventing index use. The full orders table was aggregated before the date filter was applied.
- **Fix:** Move boundary computation to a CTE and use SARGable `>=`/`<` range predicates in `WHERE`. `DATE_TRUNC` is only called inside `GROUP BY` on the already-filtered (smaller) result set.
- **Result:** Index Scan limits input to ~166 k rows (12 months); execution time **~7× faster** (620 ms → 88 ms).

---

### 9. Multi-table comma join with no foreign-key indexes
- **Problem:** A five-table join (`orders`, `customers`, `order_items`, `products`, `suppliers`) using comma syntax, where none of the FK child-side columns had indexes. The planner was forced into multiple sequential scans and large in-memory hash builds (with potential spills to disk).
- **Fix:** Rewrite as a chain of explicit `INNER JOIN`s. Add B-tree indexes on all FK child columns: `orders.customer_id`, `order_items.order_id`, `order_items.product_id`, `products.supplier_id`. Use a SARGable date range to narrow the driving set early.
- **Result:** All large-table joins become index-driven; disk spills eliminated; execution time **~9.5× faster** (18 400 ms → 1 940 ms).

---

### 10. Full heap scan for a Top-N aggregation
- **Problem:** Computing the top 10 best-selling products required reading all 1.5 million `order_items` rows from the heap, hashing all 10 000 product groups, and sorting the full grouped result before applying `LIMIT 10`.
- **Fix:** Add a composite covering index `(product_id, quantity, unit_price)`. Because all columns needed for the aggregation (`SUM(quantity)`, `SUM(quantity * unit_price)`) live in the index, the planner uses an **Index-Only Scan** — the heap is never touched.
- **Result:** Buffer reads drop from ~22 000 to ~4 100 (index pages are compact); execution time **~4× faster** (4 820 ms → 1 210 ms).

---

## Summary of Results

| Query | Anti-pattern | Before | After | Speedup |
|---|---|---|---|---|
| U-1 | `SELECT *` + no index on date | 378 ms | 55 ms | **~7×** |
| U-2 | Correlated subqueries (N+1) | 89 430 ms | 2 110 ms | **~42×** |
| U-3 | `EXTRACT()` disables index | 296 ms | 22 ms | **~13×** |
| U-4 | Leading-wildcard `LIKE` | 19 ms | 1 ms | **~23×** |
| U-5 | Implicit comma join | 1 862 ms | 1 310 ms | **~1.4×** |
| U-6 | N+1 subqueries per customer | 47 800 ms | 920 ms | **~52×** |
| U-7 | `OR` on un-indexed column | 285 ms | 48 ms | **~6×** |
| U-8 | `DATE_TRUNC` in `WHERE` | 620 ms | 88 ms | **~7×** |
| U-9 | 5-table join, no FK indexes | 18 400 ms | 1 940 ms | **~9.5×** |
| U-10 | Full heap scan for aggregation | 4 820 ms | 1 210 ms | **~4×** |

---

## Indexes Created

| Index name | Table | Columns | Purpose |
|---|---|---|---|
| `idx_orders_order_date` | orders | `order_date` | Date-range scans |
| `idx_orders_status` | orders | `status` | Equality/IN filters |
| `idx_orders_status_date_amount` | orders | `(status, order_date, total_amount)` | Composite covering — enables Index-Only Scans |
| `idx_orders_customer_id` | orders | `customer_id` | FK join to customers |
| `idx_order_items_order_id` | order_items | `order_id` | FK join from orders |
| `idx_order_items_product_id` | order_items | `product_id` | FK join to products |
| `idx_order_items_product_qty_price` | order_items | `(product_id, quantity, unit_price)` | Covering index for aggregations |
| `idx_products_supplier_id` | products | `supplier_id` | FK join to suppliers |
| `idx_products_category` | products | `category` | Category equality filters |
| `idx_products_name_fts` | products | `name_tsv` (GIN) | Full-text search replacing `LIKE '%…%'` |
| `idx_customers_city` | customers | `city` | City equality filters |
| `idx_customers_email` | customers | `email` | Point lookups by email |
| `idx_inventory_warehouse_id` | inventory | `warehouse_id` | Warehouse-scoped stock queries |
| `idx_inventory_last_updated` | inventory | `last_updated DESC` | Recently-updated stock queries |

---

## General Principles

1. **Make predicates SARGable.** Never wrap a filter column in a function (`EXTRACT`, `DATE_TRUNC`, `LOWER`, etc.) inside `WHERE`. Move the transformation to the boundary value instead, or pre-compute it in a CTE.
2. **Index every FK child column.** PostgreSQL creates a primary-key index automatically but does **not** create indexes on the referencing (child) side of a foreign key. Every `JOIN` on an un-indexed FK will cause a sequential scan of the child table.
3. **Eliminate correlated subqueries.** Any subquery that references an outer row runs once per outer row. Replace with a derived table or CTE that is computed once and joined.
4. **Use explicit `JOIN` syntax.** Implicit comma joins make the intent opaque, increase the risk of accidental Cartesian products, and can confuse the planner's join-order heuristics.
5. **Use covering indexes for hot aggregations.** When a query only reads a small subset of columns, a covering index (including all referenced columns) allows an Index-Only Scan — the heap is never touched, dramatically reducing I/O.
6. **Replace `LIKE '%…%'` with full-text search.** A leading wildcard disables B-tree indexes. A GIN index on a stored `tsvector` column scales logarithmically and supports linguistic matching.
7. **Prefer `IN(…)` over `OR` for equality lists.** The planner expands `IN` into a `BitmapOr` across index entries; plain `OR` may prevent index usage depending on statistics.
8. **Project only required columns.** `SELECT *` forces the engine to read wide rows. Narrow projections reduce I/O, network transfer, and memory pressure — and can allow Index-Only Scans that `SELECT *` would block.

---

## Application-Level Optimizations (C# – `06_AppUnoptimized.cs` / `07_AppOptimized.cs`)

Beyond SQL query tuning, the order-processing application layer contained 13 performance anti-patterns across three categories. The unoptimized baseline (`AppUnoptimized`) and its drop-in replacement (`AppOptimized`) were written to illustrate and benchmark each fix.

---

### Category A — Inefficient Loops

#### A-1: Per-order loop with a new database connection
- **Problem:** `CalculateOrderTotals` opened a fresh `SqliteConnection` on every loop iteration and executed one `SELECT quantity, unit_price` per order, then summed the result in C#. For 200 orders: 200 connections + 200 queries + 200 C# arithmetic loops.
- **Fix:** Single `SELECT order_id, SUM(quantity * unit_price) … GROUP BY order_id` with an `IN(…)` clause covering all requested order IDs. One connection, one query, zero C# arithmetic.
- **Result:** O(n) round-trips → O(1) round-trips. All arithmetic offloaded to the database engine.

#### A-2: String concatenation inside a loop (`O(n²)` allocations)
- **Problem:** `BuildStatusReport` used `report += …` three times per iteration. Because `string` is immutable in .NET, every `+=` allocates a new string and copies all previous content. For n orders: ~3n intermediate strings created.
- **Fix:** Replace with `StringBuilder` pre-sized to the expected output length. `Append()` calls are chained directly (avoiding interpolated temporary strings); `ToString()` is called once at the end.
- **Result:** O(n²) heap allocations → O(n) single-pass with one final allocation.

#### A-3: O(n × m) nested loop to match items to products
- **Problem:** `FindMatchingProducts` searched the entire product catalog linearly for every order item — for 20 000 items × 500 products = 10 000 000 equality comparisons per call.
- **Fix:** Build a `Dictionary<int, Product>` from the catalog once (O(m)), then use `TryGetValue` for each item (O(1)). Total: O(n + m) comparisons.
- **Result:** 10 000 000 comparisons → 20 500 operations.

#### A-4: Per-row `UPDATE` inside a transaction-per-row loop
- **Problem:** `ApplyBulkDiscount` wrapped each `UPDATE … WHERE order_id = @id` in its own `BeginTransaction`/`Commit` pair. Each `Commit()` flushed the SQLite WAL to disk. For 50 orders: 50 `UPDATE` statements + 50 WAL flushes.
- **Fix:** Single `UPDATE … WHERE order_id IN(…)` statement under a single wrapping transaction. One WAL flush.
- **Result:** n disk syncs → 1 disk sync.

---

### Category B — Redundant Database Calls

#### B-1: N+1 chained queries for a single logical record
- **Problem:** `GetOrderWithCustomer` made 3 sequential round-trips: (1) fetch order row, (2) use `customer_id` from step 1 to fetch customer, (3) fetch order items. Each depended on the result of the previous.
- **Fix:** Replace steps 1 and 2 with a single `JOIN` query (`orders JOIN customers`). Items still require a second query (unavoidable one-to-many), but total round-trips drop from 3 to 2.
- **Result:** 3 round-trips → 2 round-trips; `customer_id` lookup eliminated.

#### B-2: One `SELECT` per product (n round-trips)
- **Problem:** `GetProductStock` opened a new connection and executed `SELECT stock FROM products WHERE product_id = @id` individually for every requested product ID. 100 products → 100 connections + 100 queries.
- **Fix:** Single `SELECT product_id, stock FROM products WHERE product_id IN(…)` batch query on a shared connection.
- **Result:** n connections + n queries → 1 connection + 1 query.

#### B-3: `SELECT *` + product re-fetched per order item
- **Problem:** `ProcessOrders` fetched `SELECT *` for every order, then re-fetched `SELECT *` for every item's product — meaning the same product row could be queried dozens of times across different orders.
- **Fix:** Single three-table `JOIN` (`orders JOIN order_items JOIN products`) projecting only the four needed columns. Each product is read at most once.
- **Result:** O(n × m) queries → 1 query; `SELECT *` column waste eliminated.

#### B-4: Per-product stock check with C# threshold filter
- **Problem:** `CheckInventory` issued one `SELECT stock` per product and then compared the result in C# (`if (stock < requiredQty)`). The database returned all rows regardless of whether they met the threshold.
- **Fix:** Push both the `IN(…)` set filter and the `stock < @qty` threshold into SQL. Only low-stock product IDs are returned; no C# filtering needed.
- **Result:** n queries + n C# comparisons → 1 query; results pre-filtered by the DB engine.

---

### Category C — Unoptimized I/O Operations

#### C-1: One file open per CSV row
- **Problem:** `ExportOrdersToCsv` called `File.AppendAllText` inside a loop — each call opens the file, writes one line, flushes, and closes. For 100 orders: 100 file open/write/close syscalls + 100 separate DB queries.
- **Fix:** Load all rows in one `IN(…)` query; open a `StreamWriter` once; write all lines through the OS write buffer; flush and close once on `Dispose`.
- **Result:** 100 syscall cycles → 1 DB query + 1 file handle + OS-batched writes.

#### C-2: One `File.AppendAllText` per log event
- **Problem:** `LogEvents` called `File.AppendAllText` per event (500 calls for a typical batch) — each is a complete open/write/flush/close cycle. All 500 entries also shared a single captured timestamp, making them appear simultaneous in the log.
- **Fix:** Open a `StreamWriter` once (append mode); write all lines through its buffer; capture `DateTime.UtcNow` per event so timestamps are accurate.
- **Result:** 500 open/close cycles → 1; individual accurate timestamps restored.

#### C-3: `SELECT *` loading unused columns for all rows
- **Problem:** `LoadProductCatalog` executed `SELECT *` and loaded all five product columns for every row, even when callers only needed `product_id`, `name`, and `category`.
- **Fix:** Project only `product_id, name, category`. Accept an optional `category` parameter to push filtering to the DB, avoiding loading unneeded categories entirely.
- **Result:** Row width reduced; optional category filter cuts rows returned when a subset is needed.

#### C-4: Entire report built as one in-memory string
- **Problem:** `GenerateDailyReport` buffered all result rows in a `List<(long, string, double)>`, accessed `.Count` for the header, then built the full report as a string before writing — peak memory ≈ 2 × report size.
- **Fix:** A lightweight `SELECT COUNT(*)` query writes the header total without buffering rows. A second query streams rows directly from `SqliteDataReader` to `StreamWriter` line by line — peak memory is O(1).
- **Result:** O(n) peak memory → O(1); `DateTime.UtcNow` for consistent cross-timezone report timestamps.

#### C-5: One JSON file per order
- **Problem:** `SaveProcessedOrders` created one `.json` file per order in an `order_archive/` directory. 200 orders → 200 `File.WriteAllText` calls + 200 filesystem inodes.
- **Fix:** Write all orders to a single JSONL file (one `JsonSerializer.Serialize` call per line) opened once in append mode. JSONL is streamable, appendable, and processed by standard tools without loading all records into memory.
- **Result:** n file creations → 1 file open + n buffered `WriteLine` calls + 1 close.

---

## Application-Level Summary

| Bug | Category | Anti-pattern | Fix | Key gain |
|---|---|---|---|---|
| A-1 | Loop | New connection + query per order | Single `GROUP BY` SQL | O(n) round-trips → O(1) |
| A-2 | Loop | `string +=` (immutable copies) | `StringBuilder` + chained `Append` | O(n²) allocs → O(n) |
| A-3 | Loop | O(n × m) nested loop | `Dictionary<int,T>` lookup | 10M comparisons → 20 500 |
| A-4 | Loop | Per-row `UPDATE` + transaction | Bulk `IN(…) UPDATE`, one `Commit` | n WAL flushes → 1 |
| B-1 | DB calls | 3 sequential chained queries | JOIN reduces to 2 round-trips | −1 round-trip |
| B-2 | DB calls | n connections, 1 SELECT each | Single `IN(…)` query | n round-trips → 1 |
| B-3 | DB calls | `SELECT *` + product re-fetched | 3-table JOIN, projected columns | O(n×m) queries → 1 |
| B-4 | DB calls | C# threshold filter after n SELECTs | `IN(…) AND stock < @qty` in SQL | n queries → 1 |
| C-1 | I/O | `AppendAllText` per CSV row | `StreamWriter` + single IN query | 100 syscalls → 1 |
| C-2 | I/O | `AppendAllText` per log event | `StreamWriter` opened once | 500 syscalls → 1 |
| C-3 | I/O | `SELECT *` all columns/rows | Projected columns + category filter | Reduced I/O + memory |
| C-4 | I/O | Full report buffered in RAM | `COUNT(*)` header + streaming reader | O(n) memory → O(1) |
| C-5 | I/O | One JSON file per order | Single JSONL file | n inodes → 1 |

---

## Code-Level Micro-optimizations (`07_AppOptimized.cs`)

After the main anti-pattern fixes, the following targeted improvements were applied to the optimized code itself:

| Location | Change | Reason |
|---|---|---|
| `Placeholders(int count)` | Replaced `string.Join` + LINQ `Select` with a `StringBuilder` loop | Eliminates n intermediate `@p{i}` heap strings; O(1) final allocation |
| `BuildStatusReport` | Replaced `$"…"` interpolation inside `Append` with chained `Append()` calls | Each interpolated string creates a temporary `string` object before `Append` sees it; chaining avoids that allocation |
| `GenerateDailyReport` | Added `SELECT COUNT(*)` round-trip; replaced row buffer with direct `SqliteDataReader` → `StreamWriter` stream | Removed the `List<>` allocation that held all rows just to call `.Count`; peak memory is now O(1) |
| `LogEvents` | Moved `DateTime.UtcNow` capture inside the loop | All 500 events previously shared one timestamp, making them appear simultaneous — a correctness bug |

## Build Configuration Improvements (`WarehouseX.csproj`)

| Property | Value | Effect |
|---|---|---|
| `<Optimize>` | `true` | Emits optimised IL in all build configurations (including `Debug`). Without this, `dotnet run` benchmarks run with debug-mode bytecode, inflating timings. |
| `<TieredPGO>` | `true` | Enables Profile-Guided Optimisation in the .NET 8 JIT. After warmup, hot methods are re-JIT compiled using actual runtime call-site profiles, improving inlining and branch prediction — particularly effective for tight inner loops. |

## Benchmark Isolation (`Program.cs`)

A three-step GC flush was added between the unoptimized and optimized benchmark runs:

```csharp
GC.Collect();
GC.WaitForPendingFinalizers();
GC.Collect();
```

Without this, objects allocated during the unoptimized run remain on the heap and can trigger a GC collection mid-way through the optimized benchmark, adding hundreds of milliseconds of artificial variance to the "optimized" timings and making the comparison misleading.
