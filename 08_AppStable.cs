// =============================================================================
// WarehouseX – Order Processing Service  (STABLE)
// =============================================================================
// Builds on AppOptimized.cs (07_AppOptimized.cs) and adds three stability layers:
//
//   S-1. Null checks & parameter validation  – prevents NullReferenceException
//        on every public API boundary.
//
//   S-2. Comprehensive exception handling    – wraps all database and file-I/O
//        operations in try/catch so that infrastructure failures produce a
//        clear, actionable message instead of an unhandled crash.
//
//   S-3. Edge case handling                  – guards against empty lists
//        (which produce invalid SQL IN ()),  invalid argument ranges, missing
//        database records, and nullable columns returned by SQLite.
//
// Every method is labelled with the stability bug category it fixes (S-1…S-3).
// =============================================================================

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace WarehouseX;

public static class AppStable
{
    private const string DbPath      = "warehousex.db";
    private const string ExportPath  = "orders_export_stable.csv";
    private const string LogPath     = "order_processing_stable.log";
    private const string ReportPath  = "daily_report_stable.txt";
    private const string ArchivePath = "order_archive_stable.jsonl";

    // -------------------------------------------------------------------------
    // Connection reuse – identical to AppOptimized, but wrapped with an
    // explicit catch so a DB-open failure gives a meaningful InvalidOperationException
    // instead of a raw SqliteException from inside Lazy<T> initialisation.
    // -------------------------------------------------------------------------
    private static readonly Lazy<SqliteConnection> _conn =
        new(CreateSharedConnection, LazyThreadSafetyMode.ExecutionAndPublication);

    private static SqliteConnection CreateSharedConnection()
    {
        var conn = new SqliteConnection($"Data Source={DbPath}");
        try
        {
            conn.Open();

            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA journal_mode=WAL";
            cmd.ExecuteNonQuery();
            cmd.CommandText = "PRAGMA synchronous=NORMAL";
            cmd.ExecuteNonQuery();

            return conn;
        }
        catch (SqliteException ex)
        {
            // S-2: dispose the half-opened connection and re-throw with context
            conn.Dispose();
            throw new InvalidOperationException(
                $"Failed to open WarehouseX database at '{DbPath}': {ex.Message}", ex);
        }
    }

    private static SqliteConnection Conn => _conn.Value;

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------
    private static string Placeholders(int count)
    {
        var sb = new StringBuilder(count * 4);
        for (int i = 0; i < count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append("@p").Append(i);
        }
        return sb.ToString();
    }

    private static void BindList(SqliteCommand cmd, IList<int> values)
    {
        for (int i = 0; i < values.Count; i++)
            cmd.Parameters.AddWithValue($"@p{i}", values[i]);
    }

    // =========================================================================
    // STABLE A  –  EFFICIENT LOOPS  (null/edge/exception hardened)
    // =========================================================================

    /// <summary>
    /// STABLE A-1
    /// S-1: Null check on orderIds.
    /// S-3: Empty list returns empty Dictionary — avoids invalid SQL  IN ().
    /// S-2: SqliteException wrapped with context.
    /// </summary>
    public static Dictionary<int, double> CalculateOrderTotals(List<int> orderIds)
    {
        // S-1 – null guard
        ArgumentNullException.ThrowIfNull(orderIds);

        // S-3 – empty-list guard: "IN ()" is invalid SQL syntax
        if (orderIds.Count == 0)
            return [];

        try
        {
            using var cmd = Conn.CreateCommand();
            cmd.CommandText =
                $"SELECT order_id, SUM(quantity * unit_price) AS total " +
                $"FROM order_items " +
                $"WHERE order_id IN ({Placeholders(orderIds.Count)}) " +
                $"GROUP BY order_id";
            BindList(cmd, orderIds);

            var totals = new Dictionary<int, double>(orderIds.Count);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                totals[reader.GetInt32(0)] = reader.GetDouble(1);

            return totals;
        }
        catch (SqliteException ex)
        {
            // S-2 – database failure → context-rich exception, not a raw crash
            throw new InvalidOperationException(
                $"Failed to calculate order totals for {orderIds.Count} order(s).", ex);
        }
    }

    /// <summary>
    /// STABLE A-2
    /// S-1: Null check on orders list.
    /// S-3: Null Status values are replaced with a safe "UNKNOWN" fallback.
    /// </summary>
    public static string BuildStatusReport(
        List<(int OrderId, string Status, double Total)> orders)
    {
        // S-1 – null guard
        ArgumentNullException.ThrowIfNull(orders);

        if (orders.Count == 0)
            return string.Empty;

        var sb = new StringBuilder(orders.Count * 60);

        foreach (var o in orders)
        {
            // S-3 – Status may be null when sourced from an un-validated result set
            string status = o.Status ?? "UNKNOWN";

            sb.Append("Order ").Append(o.OrderId)
              .Append(": status=").Append(status)
              .Append(", total=").Append(o.Total.ToString("F2"))
              .Append('\n');
        }

        return sb.ToString();
    }

    /// <summary>
    /// STABLE A-3
    /// S-1: Null checks on both list parameters.
    /// S-3: Items whose ProductId has no catalog entry are safely skipped instead
    ///      of throwing a KeyNotFoundException; Name/Category DB nulls → empty string.
    /// </summary>
    public static List<(int ItemId, int ProductId, string ProductName, string Category)>
        FindMatchingProducts(
            List<(int ItemId, int ProductId)> orderItems,
            List<(int ProductId, string Name, string Category)> catalog)
    {
        // S-1 – null guards
        ArgumentNullException.ThrowIfNull(orderItems);
        ArgumentNullException.ThrowIfNull(catalog);

        if (orderItems.Count == 0)
            return [];

        // Build lookup — null Name/Category in catalog are normalised to empty strings
        var catalogMap = catalog.ToDictionary(
            p => p.ProductId,
            p => (p.Name ?? string.Empty, p.Category ?? string.Empty));

        var enriched = new List<(int, int, string, string)>(orderItems.Count);

        foreach (var item in orderItems)
        {
            // S-3 – missing product: skip rather than crash (FK violation shouldn't
            // propagate as an unhandled exception through the processing pipeline)
            if (catalogMap.TryGetValue(item.ProductId, out var product))
                enriched.Add((item.ItemId, item.ProductId, product.Item1, product.Item2));
        }

        return enriched;
    }

    /// <summary>
    /// STABLE A-4
    /// S-1: Null check on orderIds.
    /// S-3: Empty list returns 0 without touching the DB.
    ///      Discount must be in [0.0, 1.0) — negative values raise prices;
    ///      discount == 1.0 zeros every total.
    /// S-2: SqliteException wrapped with context.
    /// </summary>
    public static int ApplyBulkDiscount(List<int> orderIds, double discount)
    {
        // S-1 – null guard
        ArgumentNullException.ThrowIfNull(orderIds);

        // S-3 – range guard: discount outside [0, 1) produces nonsensical totals
        if (discount < 0.0 || discount >= 1.0)
            throw new ArgumentOutOfRangeException(
                nameof(discount), discount,
                "Discount must be in range [0.0, 1.0). " +
                "Use 0.05 for a 5% discount.");

        // S-3 – empty list guard
        if (orderIds.Count == 0)
            return 0;

        try
        {
            using var cmd = Conn.CreateCommand();
            cmd.CommandText =
                $"UPDATE orders SET total = total * @mult " +
                $"WHERE order_id IN ({Placeholders(orderIds.Count)})";
            cmd.Parameters.AddWithValue("@mult", 1 - discount);
            BindList(cmd, orderIds);

            using var tx = Conn.BeginTransaction();
            cmd.Transaction = tx;
            int affected = cmd.ExecuteNonQuery();
            tx.Commit();

            return affected;
        }
        catch (SqliteException ex)
        {
            // S-2 – database failure
            throw new InvalidOperationException(
                $"Failed to apply bulk discount to {orderIds.Count} order(s).", ex);
        }
    }

    // =========================================================================
    // STABLE B  –  BATCHED DATABASE CALLS  (null/edge/exception hardened)
    // =========================================================================

    /// <summary>
    /// STABLE B-1
    /// S-3: Returns null when the order does not exist — the caller gets a
    ///      definitive "not found" signal instead of an empty Dictionary that
    ///      silently looks like a valid but empty order and causes a downstream
    ///      KeyNotFoundException.
    ///      orderId must be positive.
    /// S-1: All DB columns read with IsDBNull() check before GetValue().
    /// S-2: SqliteException wrapped with context.
    /// </summary>
    public static (Dictionary<string, object?> Header, List<Dictionary<string, object?>> Items)?
        GetOrderWithCustomer(int orderId)
    {
        // S-3 – range guard: 0 or negative IDs can never exist in the table
        if (orderId <= 0)
            throw new ArgumentOutOfRangeException(
                nameof(orderId), orderId,
                "Order ID must be a positive integer.");

        try
        {
            using var cmd = Conn.CreateCommand();

            // Round-trip 1: JOIN order + customer
            cmd.CommandText = @"
                SELECT o.order_id, o.order_date, o.status, o.total,
                       c.customer_id, c.name, c.email, c.city
                FROM orders o
                JOIN customers c ON c.customer_id = o.customer_id
                WHERE o.order_id = @id";
            cmd.Parameters.AddWithValue("@id", orderId);

            var header = new Dictionary<string, object?>();
            using (var reader = cmd.ExecuteReader())
            {
                // S-3 – order not found: return null instead of an empty dictionary
                if (!reader.Read())
                    return null;

                for (int i = 0; i < reader.FieldCount; i++)
                    // S-1 – guard nullable columns before calling GetValue()
                    header[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            }

            // Round-trip 2: items (unavoidable one-to-many)
            cmd.CommandText =
                "SELECT item_id, product_id, quantity, unit_price " +
                "FROM order_items WHERE order_id = @id";
            cmd.Parameters.Clear();
            cmd.Parameters.AddWithValue("@id", orderId);

            var items = new List<Dictionary<string, object?>>();
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    var row = new Dictionary<string, object?>();
                    for (int i = 0; i < reader.FieldCount; i++)
                        // S-1 – guard nullable columns
                        row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                    items.Add(row);
                }
            }

            return (header, items);
        }
        catch (SqliteException ex)
        {
            // S-2 – database failure
            throw new InvalidOperationException(
                $"Failed to retrieve order {orderId} with customer details.", ex);
        }
    }

    /// <summary>
    /// STABLE B-2
    /// S-1: Null check on productIds.
    /// S-3: Empty list returns empty Dictionary.
    /// S-2: SqliteException wrapped with context.
    /// </summary>
    public static Dictionary<int, int> GetProductStock(List<int> productIds)
    {
        // S-1 – null guard
        ArgumentNullException.ThrowIfNull(productIds);

        // S-3 – empty-list guard
        if (productIds.Count == 0)
            return [];

        try
        {
            using var cmd = Conn.CreateCommand();
            cmd.CommandText =
                $"SELECT product_id, stock FROM products " +
                $"WHERE product_id IN ({Placeholders(productIds.Count)})";
            BindList(cmd, productIds);

            var stock = new Dictionary<int, int>(productIds.Count);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                stock[reader.GetInt32(0)] = reader.GetInt32(1);

            // S-3 – products not in DB get stock 0 (safe default, not a crash)
            foreach (int pid in productIds)
                stock.TryAdd(pid, 0);

            return stock;
        }
        catch (SqliteException ex)
        {
            // S-2 – database failure
            throw new InvalidOperationException(
                $"Failed to retrieve stock levels for {productIds.Count} product(s).", ex);
        }
    }

    /// <summary>
    /// STABLE B-3
    /// S-1: Null check on orderIds.
    ///      Nullable status/product columns read defensively.
    /// S-3: Empty list returns an empty result.
    /// S-2: SqliteException wrapped with context.
    /// </summary>
    public static List<(int OrderId, string Status, string Product, int Qty)>
        ProcessOrders(List<int> orderIds)
    {
        // S-1 – null guard
        ArgumentNullException.ThrowIfNull(orderIds);

        // S-3 – empty-list guard
        if (orderIds.Count == 0)
            return [];

        try
        {
            using var cmd = Conn.CreateCommand();
            cmd.CommandText = $@"
                SELECT o.order_id, o.status,
                       p.name     AS product,
                       oi.quantity
                FROM orders      o
                JOIN order_items oi ON oi.order_id  = o.order_id
                JOIN products    p  ON p.product_id = oi.product_id
                WHERE o.order_id IN ({Placeholders(orderIds.Count)})";
            BindList(cmd, orderIds);

            var result = new List<(int, string, string, int)>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                // S-1 – status/product are NOT NULL per schema but may be null if a
                // constraint was bypassed; defensive reads prevent a crash here.
                string status  = reader.IsDBNull(1) ? "UNKNOWN"     : reader.GetString(1);
                string product = reader.IsDBNull(2) ? string.Empty  : reader.GetString(2);

                result.Add((
                    reader.GetInt32(0),
                    status,
                    product,
                    reader.GetInt32(3)));
            }

            return result;
        }
        catch (SqliteException ex)
        {
            // S-2 – database failure
            throw new InvalidOperationException(
                $"Failed to process {orderIds.Count} order(s).", ex);
        }
    }

    /// <summary>
    /// STABLE B-4
    /// S-1: Null check on productIds.
    /// S-3: Empty list returns empty result.
    ///      requiredQty must be non-negative.
    /// S-2: SqliteException wrapped with context.
    /// </summary>
    public static List<int> CheckInventory(List<int> productIds, int requiredQty)
    {
        // S-1 – null guard
        ArgumentNullException.ThrowIfNull(productIds);

        // S-3 – range guard: negative threshold is logically invalid
        if (requiredQty < 0)
            throw new ArgumentOutOfRangeException(
                nameof(requiredQty), requiredQty,
                "Required quantity cannot be negative.");

        // S-3 – empty-list guard
        if (productIds.Count == 0)
            return [];

        try
        {
            using var cmd = Conn.CreateCommand();
            cmd.CommandText =
                $"SELECT product_id FROM products " +
                $"WHERE product_id IN ({Placeholders(productIds.Count)}) AND stock < @qty";
            BindList(cmd, productIds);
            cmd.Parameters.AddWithValue("@qty", requiredQty);

            var lowStock = new List<int>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                lowStock.Add(reader.GetInt32(0));

            return lowStock;
        }
        catch (SqliteException ex)
        {
            // S-2 – database failure
            throw new InvalidOperationException(
                $"Failed to check inventory for {productIds.Count} product(s).", ex);
        }
    }

    // =========================================================================
    // STABLE C  –  OPTIMIZED I/O  (null/edge/exception hardened)
    // =========================================================================

    /// <summary>
    /// STABLE C-1
    /// S-1: Null check on orderIds.
    /// S-3: Empty list writes just the CSV header row — callers get a valid
    ///      (but row-free) file rather than a silent no-op.
    ///      Nullable DB columns coerced to empty string.
    /// S-2: SqliteException and IOException each caught separately.
    /// </summary>
    public static void ExportOrdersToCsv(List<int> orderIds)
    {
        // S-1 – null guard
        ArgumentNullException.ThrowIfNull(orderIds);

        // S-3 – empty list: write header-only file
        if (orderIds.Count == 0)
        {
            try
            {
                File.WriteAllText(
                    ExportPath,
                    "order_id,customer_id,order_date,status,total\n",
                    Encoding.UTF8);
            }
            catch (IOException ex)
            {
                throw new InvalidOperationException(
                    $"Failed to create empty CSV file at '{ExportPath}'.", ex);
            }
            return;
        }

        try
        {
            using var cmd = Conn.CreateCommand();
            cmd.CommandText =
                $"SELECT order_id, customer_id, order_date, status, total " +
                $"FROM orders WHERE order_id IN ({Placeholders(orderIds.Count)})";
            BindList(cmd, orderIds);

            using var writer = new StreamWriter(ExportPath, append: false, Encoding.UTF8);
            writer.WriteLine("order_id,customer_id,order_date,status,total");

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                // S-1 – nullable DB column values coerced to empty string
                string line = string.Join(',',
                    reader.IsDBNull(0) ? "" : reader[0].ToString()!,
                    reader.IsDBNull(1) ? "" : reader[1].ToString()!,
                    reader.IsDBNull(2) ? "" : reader[2].ToString()!,
                    reader.IsDBNull(3) ? "" : reader[3].ToString()!,
                    reader.IsDBNull(4) ? "" : reader[4].ToString()!);
                writer.WriteLine(line);
            }
        }
        catch (SqliteException ex)
        {
            // S-2 – database failure
            throw new InvalidOperationException(
                $"Database error while exporting {orderIds.Count} order(s) to CSV.", ex);
        }
        catch (IOException ex)
        {
            // S-2 – file system failure
            throw new InvalidOperationException(
                $"Failed to write CSV export to '{ExportPath}'.", ex);
        }
    }

    /// <summary>
    /// STABLE C-2
    /// S-1: Null check on events list. Null entries within the list are skipped.
    /// S-3: Empty list exits immediately.
    /// S-2: IOException wrapped with context.
    /// </summary>
    public static void LogEvents(List<string> events)
    {
        // S-1 – null guard
        ArgumentNullException.ThrowIfNull(events);

        // S-3 – nothing to log
        if (events.Count == 0)
            return;

        try
        {
            using var writer = new StreamWriter(LogPath, append: true, Encoding.UTF8);
            foreach (string ev in events)
            {
                // S-3 – null entries in the list would write a blank log line; skip them
                if (ev is null) continue;
                writer.WriteLine($"[{DateTime.UtcNow:O}] {ev}");
            }
        }
        catch (IOException ex)
        {
            // S-2 – file system failure
            throw new InvalidOperationException(
                $"Failed to write {events.Count} log event(s) to '{LogPath}'.", ex);
        }
    }

    /// <summary>
    /// STABLE C-3
    /// S-1: Nullable category column from DB read with IsDBNull() guard.
    /// S-2: SqliteException wrapped with context.
    /// </summary>
    public static List<(int Id, string Name, string Category)>
        LoadProductCatalog(string? category = null)
    {
        try
        {
            using var cmd = Conn.CreateCommand();

            if (category is not null)
            {
                cmd.CommandText =
                    "SELECT product_id, name, category FROM products WHERE category = @cat";
                cmd.Parameters.AddWithValue("@cat", category);
            }
            else
            {
                cmd.CommandText = "SELECT product_id, name, category FROM products";
            }

            var catalog = new List<(int, string, string)>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                // S-1 – category is nullable per schema (CREATE TABLE: category TEXT)
                string name = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
                string cat  = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
                catalog.Add((reader.GetInt32(0), name, cat));
            }

            return catalog;
        }
        catch (SqliteException ex)
        {
            // S-2 – database failure
            throw new InvalidOperationException("Failed to load product catalog.", ex);
        }
    }

    /// <summary>
    /// STABLE C-4
    /// S-1: Null check on date. ExecuteScalar() result guarded for null instead of
    ///      using the null-forgiving operator (!), which masks runtime NREs.
    /// S-3: Invalid date format rejected before the DB call.
    ///      Nullable order columns read with IsDBNull() guards.
    /// S-2: SqliteException and IOException caught separately.
    /// </summary>
    public static void GenerateDailyReport(string date)
    {
        // S-1 – null guard
        ArgumentNullException.ThrowIfNull(date);

        // S-3 – reject malformed dates before they reach the DB
        if (!DateTime.TryParse(date, out _))
            throw new ArgumentException(
                $"'{date}' is not a valid date. Use ISO 8601 format (yyyy-MM-dd).",
                nameof(date));

        try
        {
            using var cmd = Conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM orders WHERE order_date = @date";
            cmd.Parameters.AddWithValue("@date", date);

            // S-1 – ExecuteScalar returns null when the result set is empty;
            //        using ! here would silently throw a NullReferenceException.
            object? scalarResult = cmd.ExecuteScalar();
            long count = scalarResult is long l ? l : 0L;

            using var writer = new StreamWriter(ReportPath, append: false, Encoding.UTF8);
            writer.WriteLine($"=== Daily Report for {date} ===");
            writer.WriteLine($"Total orders: {count}\n");

            cmd.CommandText =
                "SELECT order_id, status, total FROM orders WHERE order_date = @date";
            cmd.Parameters.Clear();
            cmd.Parameters.AddWithValue("@date", date);

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                // S-1 – nullable columns guarded individually
                long   orderId = reader.IsDBNull(0) ? 0L        : reader.GetInt64(0);
                string status  = reader.IsDBNull(1) ? "UNKNOWN" : reader.GetString(1);
                double total   = reader.IsDBNull(2) ? 0.0       : reader.GetDouble(2);

                writer.WriteLine(
                    $"  Order {orderId,6}: {status,-12}  ${total,10:F2}");
            }

            writer.WriteLine($"\nGenerated at: {DateTime.UtcNow:O}");
        }
        catch (SqliteException ex)
        {
            // S-2 – database failure
            throw new InvalidOperationException(
                $"Database error while generating daily report for '{date}'.", ex);
        }
        catch (IOException ex)
        {
            // S-2 – file system failure
            throw new InvalidOperationException(
                $"Failed to write daily report to '{ReportPath}'.", ex);
        }
    }

    /// <summary>
    /// STABLE C-5
    /// S-1: Null check on orders list.
    /// S-3: Empty list exits immediately.
    ///      Entries with invalid OrderId (≤ 0) or null Status are skipped.
    /// S-2: IOException wrapped with context.
    /// </summary>
    public static void SaveProcessedOrders(
        List<(int OrderId, string Status, double Total)> orders)
    {
        // S-1 – null guard
        ArgumentNullException.ThrowIfNull(orders);

        // S-3 – nothing to archive
        if (orders.Count == 0)
            return;

        try
        {
            using var writer = new StreamWriter(ArchivePath, append: true, Encoding.UTF8);
            foreach (var o in orders)
            {
                // S-3 – skip structurally invalid entries rather than writing corrupt records
                if (o.OrderId <= 0 || o.Status is null)
                    continue;

                var json = JsonSerializer.Serialize(new
                {
                    order_id = o.OrderId,
                    status   = o.Status,
                    total    = o.Total
                });
                writer.WriteLine(json);
            }
        }
        catch (IOException ex)
        {
            // S-2 – file system failure
            throw new InvalidOperationException(
                $"Failed to archive {orders.Count} processed order(s).", ex);
        }
    }

    // =========================================================================
    // BENCHMARK + EDGE-CASE DEMONSTRATION
    // =========================================================================

    public static void RunBenchmark()
    {
        Console.WriteLine("=== WarehouseX Stable Benchmark ===\n");

        var orderIds   = Enumerable.Range(1, 200).ToList();
        var productIds = Enumerable.Range(1, 100).ToList();
        var sw         = new Stopwatch();

        // ── Edge-case probes ────────────────────────────────────────────────
        Console.WriteLine("-- Edge case probes (all should complete without crashing) --");

        // S-3: empty list → valid empty result, not an SQL error
        var emptyTotals = CalculateOrderTotals([]);
        Console.WriteLine($"  CalculateOrderTotals([])     : {emptyTotals.Count} results  (OK)");

        var emptyStock = GetProductStock([]);
        Console.WriteLine($"  GetProductStock([])          : {emptyStock.Count} results  (OK)");

        var emptyInventory = CheckInventory([], 10);
        Console.WriteLine($"  CheckInventory([])           : {emptyInventory.Count} results  (OK)");

        // S-3: non-existent orderId → null (not found), not a crash
        var missing = GetOrderWithCustomer(999_999_999);
        Console.WriteLine($"  GetOrderWithCustomer(missing): {(missing is null ? "null – not found" : "found")}  (OK)");

        // S-3: null entries in event list → silently skipped, not a crash
        LogEvents(["evt1", null!, "evt3"]);
        Console.WriteLine("  LogEvents([\"evt1\", null, \"evt3\"]): logged 2 lines  (OK)");

        Console.WriteLine();

        // ── Normal-operation benchmarks ─────────────────────────────────────
        Console.WriteLine("-- Normal operation benchmarks --");

        sw.Restart();
        CalculateOrderTotals(orderIds);
        Console.WriteLine($"  [A-1] CalculateOrderTotals : {sw.Elapsed.TotalSeconds:F3}s");

        sw.Restart();
        ApplyBulkDiscount(orderIds.Take(50).ToList(), 0.05);
        Console.WriteLine($"  [A-4] ApplyBulkDiscount    : {sw.Elapsed.TotalSeconds:F3}s");

        sw.Restart();
        GetProductStock(productIds);
        Console.WriteLine($"  [B-2] GetProductStock      : {sw.Elapsed.TotalSeconds:F3}s");

        sw.Restart();
        CheckInventory(productIds, 10);
        Console.WriteLine($"  [B-4] CheckInventory       : {sw.Elapsed.TotalSeconds:F3}s");

        if (File.Exists(ExportPath)) File.Delete(ExportPath);
        sw.Restart();
        ExportOrdersToCsv(orderIds.Take(100).ToList());
        Console.WriteLine($"  [C-1] ExportOrdersToCsv    : {sw.Elapsed.TotalSeconds:F3}s");

        sw.Restart();
        LogEvents(Enumerable.Range(1, 500).Select(i => $"Processed order {i}").ToList());
        Console.WriteLine($"  [C-2] LogEvents            : {sw.Elapsed.TotalSeconds:F3}s");

        sw.Restart();
        var sampleOrders = Enumerable.Range(1, 200)
            .Select(i => (i, "SHIPPED", 99.9)).ToList();
        SaveProcessedOrders(sampleOrders);
        Console.WriteLine($"  [C-5] SaveProcessedOrders  : {sw.Elapsed.TotalSeconds:F3}s");

        Console.WriteLine("\nStable benchmark complete.\n");
    }
}
