// =============================================================================
// WarehouseX – Order Processing Service  (OPTIMIZED)
// =============================================================================
// Drop-in replacement for AppUnoptimized.cs.
//
// Every method is labelled with the bug ID it fixes (A-1 … C-5) and the
// technique applied.
//
// Key strategies:
//   A. Batch processing   – replace per-item loops with set-based SQL operations
//   B. Batched DB calls   – replace N+1 patterns with single JOIN / IN(…) queries
//   C. Buffered I/O       – bulk writes, connection reuse, streaming output
// =============================================================================

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace WarehouseX;

public static class AppOptimized
{
    private const string DbPath     = "warehousex.db";
    private const string ExportPath = "orders_export_opt.csv";
    private const string LogPath    = "order_processing_opt.log";
    private const string ReportPath = "daily_report_opt.txt";
    private const string ArchivePath = "order_archive.jsonl"; // single file replaces per-order files

    // -------------------------------------------------------------------------
    // FIX – Connection reuse
    // -------------------------------------------------------------------------
    // A single SqliteConnection is opened once and reused for every operation.
    // WAL journal mode allows concurrent readers alongside a single writer.
    // In a multi-threaded production service use Microsoft.Extensions.ConnectionResiliency
    // or a DbContext pool (EF Core); for this demo a lazily-initialised singleton suffices.
    // -------------------------------------------------------------------------
    private static readonly Lazy<SqliteConnection> _conn = new(CreateSharedConnection);

    private static SqliteConnection CreateSharedConnection()
    {
        var conn = new SqliteConnection($"Data Source={DbPath}");
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode=WAL";  // concurrent reads during writes
        cmd.ExecuteNonQuery();
        cmd.CommandText = "PRAGMA synchronous=NORMAL"; // safe for non-critical logs
        cmd.ExecuteNonQuery();

        return conn;
    }

    private static SqliteConnection Conn => _conn.Value;

    // -------------------------------------------------------------------------
    // Helper – build "@p0,@p1,..." placeholder string for IN clauses
    // Microsoft.Data.Sqlite requires explicit parameter placeholders per value.
    // StringBuilder avoids n intermediate @p{i} strings that LINQ Select would allocate.
    // -------------------------------------------------------------------------
    private static string Placeholders(int count)
    {
        var sb = new StringBuilder(count * 4); // '@','p', up to 4 digits, ','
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
    // FIX A  –  EFFICIENT LOOPS
    // =========================================================================

    /// <summary>
    /// FIX A-1: Single GROUP BY query computes all totals in one round-trip.
    /// The DB engine runs SUM in one pass; no C# arithmetic loop needed.
    /// One connection reused (singleton above).
    ///
    /// Before: n connections + n queries + C# summation inner loop  → O(n) round-trips
    /// After:  1 query with GROUP BY                                 → O(1) round-trips
    /// </summary>
    public static Dictionary<int, double> CalculateOrderTotals(List<int> orderIds)
    {
        using var cmd = Conn.CreateCommand();
        cmd.CommandText =
            $"SELECT order_id, SUM(quantity * unit_price) AS total " +
            $"FROM order_items " +
            $"WHERE order_id IN ({Placeholders(orderIds.Count)}) " +
            $"GROUP BY order_id";
        BindList(cmd, orderIds);

        var totals = new Dictionary<int, double>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            totals[reader.GetInt32(0)] = reader.GetDouble(1);

        return totals;
    }

    /// <summary>
    /// FIX A-2: Use StringBuilder instead of string += in a loop.
    /// StringBuilder maintains a mutable internal buffer; no intermediate
    /// string objects are allocated until ToString() is called at the end.
    ///
    /// Before: repeated += on immutable string → O(n²) allocations
    /// After:  StringBuilder.Append()           → O(n) allocations
    /// </summary>
    public static string BuildStatusReport(
        List<(int OrderId, string Status, double Total)> orders)
    {
        var sb = new StringBuilder(orders.Count * 60); // pre-size to avoid re-allocs

        foreach (var o in orders)               // chained Append avoids an intermediate
            sb.Append("Order ").Append(o.OrderId) // string that $"..." interpolation would
              .Append(": status=").Append(o.Status) // allocate before passing to Append()
              .Append(", total=").Append(o.Total.ToString("F2"))
              .Append('\n');

        return sb.ToString(); // single allocation at the end
    }

    /// <summary>
    /// FIX A-3: Build a Dictionary from the catalog once (O(m)), then resolve
    /// each item with a O(1) TryGetValue lookup.
    /// Total complexity: O(n + m) instead of O(n × m).
    ///
    /// Before: nested foreach → 10 000 000 comparisons for 20 k items × 500 products
    /// After:  dict build + O(1) lookup per item → 20 500 operations
    /// </summary>
    public static List<(int ItemId, int ProductId, string ProductName, string Category)>
        FindMatchingProducts(
            List<(int ItemId, int ProductId)> orderItems,
            List<(int ProductId, string Name, string Category)> catalog)
    {
        // Build lookup once — O(m)
        var catalogMap = catalog.ToDictionary(p => p.ProductId);

        var enriched = new List<(int, int, string, string)>(orderItems.Count);

        foreach (var item in orderItems)                         // O(n)
        {
            if (catalogMap.TryGetValue(item.ProductId, out var product)) // O(1)
                enriched.Add((item.ItemId, item.ProductId, product.Name, product.Category));
        }

        return enriched;
    }

    /// <summary>
    /// FIX A-4: Single UPDATE with WHERE order_id IN (…) replaces n individual
    /// UPDATE statements. One transaction wraps the entire batch → one WAL flush.
    ///
    /// Before: n UPDATE statements, n BeginTransaction/Commit pairs → n disk syncs
    /// After:  1 UPDATE statement, 1 transaction                    → 1 disk sync
    /// </summary>
    public static int ApplyBulkDiscount(List<int> orderIds, double discount)
    {
        using var cmd = Conn.CreateCommand();
        cmd.CommandText =
            $"UPDATE orders SET total = total * @mult " +
            $"WHERE order_id IN ({Placeholders(orderIds.Count)})";
        cmd.Parameters.AddWithValue("@mult", 1 - discount);
        BindList(cmd, orderIds);

        using var tx = Conn.BeginTransaction(); // single transaction for entire batch
        cmd.Transaction = tx;
        int affected = cmd.ExecuteNonQuery();
        tx.Commit();                            // one WAL flush

        return affected;
    }

    // =========================================================================
    // FIX B  –  BATCHED DATABASE CALLS
    // =========================================================================

    /// <summary>
    /// FIX B-1: JOIN query retrieves order + customer in one round-trip.
    /// Items require a second query (unavoidable one-to-many), cutting total
    /// round-trips from 3 to 2.
    ///
    /// Before: 3 sequential queries (order → customer → items)
    /// After:  1 JOIN query + 1 items query = 2 round-trips
    /// </summary>
    public static (Dictionary<string, object?> Header, List<Dictionary<string, object?>> Items)
        GetOrderWithCustomer(int orderId)
    {
        using var cmd = Conn.CreateCommand();

        // Round-trip 1 — JOIN eliminates the separate customer query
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
            if (reader.Read())
                for (int i = 0; i < reader.FieldCount; i++)
                    header[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
        }

        // Round-trip 2 — items (unavoidable one-to-many)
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
                    row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                items.Add(row);
            }
        }

        return (header, items);
    }

    /// <summary>
    /// FIX B-2: Single SELECT … WHERE product_id IN (…) returns all stock levels
    /// in one round-trip regardless of how many products are requested.
    ///
    /// Before: n individual SELECT statements (n round-trips, n connections)
    /// After:  1 SELECT with IN clause (1 round-trip, shared connection)
    /// </summary>
    public static Dictionary<int, int> GetProductStock(List<int> productIds)
    {
        using var cmd = Conn.CreateCommand();
        cmd.CommandText =
            $"SELECT product_id, stock FROM products " +
            $"WHERE product_id IN ({Placeholders(productIds.Count)})";
        BindList(cmd, productIds);

        var stock = new Dictionary<int, int>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            stock[reader.GetInt32(0)] = reader.GetInt32(1);

        // Fill missing product IDs with 0
        foreach (int pid in productIds)
            stock.TryAdd(pid, 0);

        return stock;
    }

    /// <summary>
    /// FIX B-3: Single three-table JOIN replaces the nested SELECT * loop.
    /// - Projects only the needed columns (no SELECT *)
    /// - Fetches all orders + items + product names in one query
    /// - Each product referenced by any item is fetched exactly once
    ///
    /// Before: n × (order query + m × product query) → O(n × m) queries
    /// After:  1 JOIN query                           → O(1) queries
    /// </summary>
    public static List<(int OrderId, string Status, string Product, int Qty)>
        ProcessOrders(List<int> orderIds)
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
            result.Add((
                reader.GetInt32(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetInt32(3)
            ));

        return result;
    }

    /// <summary>
    /// FIX B-4: Pushes both the IN filter and the threshold comparison into SQL.
    /// The DB returns only the low-stock product IDs — no C# filtering required.
    ///
    /// Before: n SELECT statements + C# comparison per product
    /// After:  1 SELECT with IN + WHERE stock &lt; @qty
    /// </summary>
    public static List<int> CheckInventory(List<int> productIds, int requiredQty)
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

    // =========================================================================
    // FIX C  –  OPTIMIZED I/O OPERATIONS
    // =========================================================================

    /// <summary>
    /// FIX C-1: Fetches all rows in one query; opens the CSV file once;
    /// writes all rows through a StreamWriter (OS write buffer handles batching).
    ///
    /// Before: n file open/close cycles + n single-row DB queries
    /// After:  1 DB query, 1 file open, 1 buffered write pass
    /// </summary>
    public static void ExportOrdersToCsv(List<int> orderIds)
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
            writer.WriteLine(
                $"{reader[0]},{reader[1]},{reader[2]},{reader[3]},{reader[4]}");

        // writer.Flush() + file close happen on Dispose — single flush
    }

    /// <summary>
    /// FIX C-2: Opens the log file once; writes all lines with a single
    /// StreamWriter pass. Explicit Encoding.UTF8 ensures consistent behaviour.
    ///
    /// Before: n File.AppendAllText calls → n open + n write + n close syscalls
    /// After:  1 StreamWriter open, n WriteLine calls (buffered), 1 close
    /// </summary>
    public static void LogEvents(List<string> events)
    {
        // Capture timestamp per event (previously captured once for the whole batch,
        // which made all entries share the same timestamp — a correctness issue).
        // The StreamWriter is still opened once and flushed once on Dispose.
        using var writer = new StreamWriter(LogPath, append: true, Encoding.UTF8);
        foreach (string ev in events)
            writer.WriteLine($"[{DateTime.UtcNow:O}] {ev}"); // buffered — OS batches writes

        // single flush on Dispose
    }

    /// <summary>
    /// FIX C-3: Projects only the three columns callers actually use;
    /// pushes an optional category filter to the DB to avoid loading the full table.
    ///
    /// Before: SELECT * loads all columns + all rows into memory
    /// After:  project needed columns; push filter to DB; only matching rows returned
    /// </summary>
    public static List<(int Id, string Name, string Category)>
        LoadProductCatalog(string? category = null)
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
            catalog.Add((reader.GetInt32(0), reader.GetString(1), reader.GetString(2)));

        return catalog;
    }

    /// <summary>
    /// FIX C-4: Streams each report line directly to the file as it is produced.
    /// Peak memory = cost of one line, not the entire report.
    /// Explicit Encoding.UTF8 ensures consistent cross-platform behaviour.
    ///
    /// Before: entire report string built in RAM → peak usage ≈ 2 × report size
    /// After:  line-by-line streaming write      → peak usage ≈ 1 line
    /// </summary>
    public static void GenerateDailyReport(string date)
    {
        using var cmd = Conn.CreateCommand();

        // Round-trip 1: lightweight COUNT(*) gives us the header total without
        // buffering every row into a List<> just to call .Count on it.
        cmd.CommandText = "SELECT COUNT(*) FROM orders WHERE order_date = @date";
        cmd.Parameters.AddWithValue("@date", date);
        long count = (long)cmd.ExecuteScalar()!;

        using var writer = new StreamWriter(ReportPath, append: false, Encoding.UTF8);
        writer.WriteLine($"=== Daily Report for {date} ===");
        writer.WriteLine($"Total orders: {count}\n");

        // Round-trip 2: stream each row directly to the file as the reader yields it.
        // Peak memory = O(1) per line instead of O(n) for the full row list.
        cmd.CommandText = "SELECT order_id, status, total FROM orders WHERE order_date = @date";
        cmd.Parameters.Clear();
        cmd.Parameters.AddWithValue("@date", date);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            writer.WriteLine(
                $"  Order {reader.GetInt64(0),6}: {reader.GetString(1),-12}  ${reader.GetDouble(2),10:F2}");

        writer.WriteLine($"\nGenerated at: {DateTime.UtcNow:O}");
    }

    /// <summary>
    /// FIX C-5: Writes all orders to a single JSONL file (one JSON object per line)
    /// instead of creating one .json file per order.
    ///
    /// Before: n file creations + n WriteAllText calls + n filesystem inodes
    /// After:  1 file open, n JsonSerializer.Serialize calls, 1 file close
    ///
    /// JSONL is streamable and appendable — ideal for batch order archives.
    /// </summary>
    public static void SaveProcessedOrders(
        List<(int OrderId, string Status, double Total)> orders)
    {
        using var writer = new StreamWriter(ArchivePath, append: true, Encoding.UTF8);

        foreach (var o in orders)
        {
            var json = JsonSerializer.Serialize(new
            {
                order_id = o.OrderId,
                status   = o.Status,
                total    = o.Total
            });
            writer.WriteLine(json); // one line per order in a single file
        }
    }

    // =========================================================================
    // BENCHMARK RUNNER
    // =========================================================================

    public static void RunBenchmark()
    {
        Console.WriteLine("=== WarehouseX Optimized Benchmark ===\n");
        // Database already bootstrapped by AppUnoptimized.BootstrapDb()

        var orderIds   = Enumerable.Range(1, 200).ToList();
        var productIds = Enumerable.Range(1, 100).ToList();
        var sw         = new Stopwatch();

        sw.Restart();
        CalculateOrderTotals(orderIds);
        Console.WriteLine($"[A-1] CalculateOrderTotals  : {sw.Elapsed.TotalSeconds:F3}s");

        sw.Restart();
        ApplyBulkDiscount(orderIds.Take(50).ToList(), 0.05);
        Console.WriteLine($"[A-4] ApplyBulkDiscount     : {sw.Elapsed.TotalSeconds:F3}s");

        sw.Restart();
        GetProductStock(productIds);
        Console.WriteLine($"[B-2] GetProductStock       : {sw.Elapsed.TotalSeconds:F3}s");

        sw.Restart();
        CheckInventory(productIds, 10);
        Console.WriteLine($"[B-4] CheckInventory        : {sw.Elapsed.TotalSeconds:F3}s");

        if (File.Exists(ExportPath)) File.Delete(ExportPath);
        sw.Restart();
        ExportOrdersToCsv(orderIds.Take(100).ToList());
        Console.WriteLine($"[C-1] ExportOrdersToCsv     : {sw.Elapsed.TotalSeconds:F3}s");

        sw.Restart();
        LogEvents(Enumerable.Range(1, 500).Select(i => $"Processed order {i}").ToList());
        Console.WriteLine($"[C-2] LogEvents             : {sw.Elapsed.TotalSeconds:F3}s");

        sw.Restart();
        var sampleOrders = Enumerable.Range(1, 200)
            .Select(i => (i, "SHIPPED", 99.9)).ToList();
        SaveProcessedOrders(sampleOrders);
        Console.WriteLine($"[C-5] SaveProcessedOrders   : {sw.Elapsed.TotalSeconds:F3}s");

        Console.WriteLine("\nOptimized benchmark complete.\n");
    }
}
