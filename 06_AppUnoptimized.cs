// =============================================================================
// WarehouseX – Order Processing Service  (UNOPTIMIZED)
// =============================================================================
// Demonstrates three categories of performance problems that Copilot flagged:
//
//   A. Inefficient loops
//   B. Redundant database calls
//   C. Unoptimized I/O operations
//
// Run RunBenchmark() for baseline timings, then compare with AppOptimized.cs.
// Requires:  Microsoft.Data.Sqlite  (NuGet)
// =============================================================================

using System.Diagnostics;
using Microsoft.Data.Sqlite;

namespace WarehouseX;

public static class AppUnoptimized
{
    private const string DbPath     = "warehousex.db";
    private const string ExportPath = "orders_export_unopt.csv";
    private const string LogPath    = "order_processing_unopt.log";
    private const string ReportPath = "daily_report_unopt.txt";

    // -------------------------------------------------------------------------
    // Database helpers
    // -------------------------------------------------------------------------

    /// <summary>Opens and returns a brand-new connection on every call — no reuse.</summary>
    private static SqliteConnection GetConnection()
    {
        var conn = new SqliteConnection($"Data Source={DbPath}");
        conn.Open();
        return conn; // caller must dispose — intentionally verbose to show the bug
    }

    public static void BootstrapDb()
    {
        using var conn = GetConnection();
        using var cmd  = conn.CreateCommand();

        // Create schema
        cmd.CommandText = @"
            CREATE TABLE IF NOT EXISTS customers (
                customer_id INTEGER PRIMARY KEY,
                name        TEXT    NOT NULL,
                email       TEXT    NOT NULL,
                city        TEXT
            );
            CREATE TABLE IF NOT EXISTS products (
                product_id  INTEGER PRIMARY KEY,
                name        TEXT    NOT NULL,
                category    TEXT,
                price       REAL    NOT NULL,
                stock       INTEGER NOT NULL DEFAULT 0
            );
            CREATE TABLE IF NOT EXISTS orders (
                order_id    INTEGER PRIMARY KEY,
                customer_id INTEGER REFERENCES customers(customer_id),
                order_date  TEXT    NOT NULL,
                status      TEXT    NOT NULL DEFAULT 'PENDING',
                total       REAL    DEFAULT 0
            );
            CREATE TABLE IF NOT EXISTS order_items (
                item_id    INTEGER PRIMARY KEY,
                order_id   INTEGER REFERENCES orders(order_id),
                product_id INTEGER REFERENCES products(product_id),
                quantity   INTEGER NOT NULL,
                unit_price REAL    NOT NULL
            );";
        cmd.ExecuteNonQuery();

        // Seed only if empty
        cmd.CommandText = "SELECT COUNT(*) FROM customers";
        if ((long)cmd.ExecuteScalar()! > 0) return;

        string[] cities      = ["Warsaw", "Krakow", "Berlin", "London"];
        string[] statuses    = ["PENDING", "PROCESSING", "SHIPPED", "DELIVERED"];
        string[] categories  = ["Electronics", "Apparel", "Tools"];

        using var tx = conn.BeginTransaction();
        cmd.Transaction = tx;

        for (int i = 1; i <= 1000; i++)
        {
            cmd.CommandText = "INSERT INTO customers VALUES (@id,@name,@email,@city)";
            cmd.Parameters.Clear();
            cmd.Parameters.AddWithValue("@id",    i);
            cmd.Parameters.AddWithValue("@name",  $"Customer {i}");
            cmd.Parameters.AddWithValue("@email", $"user{i}@mail.com");
            cmd.Parameters.AddWithValue("@city",  cities[i % 4]);
            cmd.ExecuteNonQuery();
        }
        for (int i = 1; i <= 500; i++)
        {
            cmd.CommandText = "INSERT INTO products VALUES (@id,@name,@cat,@price,@stock)";
            cmd.Parameters.Clear();
            cmd.Parameters.AddWithValue("@id",    i);
            cmd.Parameters.AddWithValue("@name",  $"Product {i}");
            cmd.Parameters.AddWithValue("@cat",   categories[i % 3]);
            cmd.Parameters.AddWithValue("@price", Math.Round(5 + (i % 200) * 1.5, 2));
            cmd.Parameters.AddWithValue("@stock", 50 + i % 100);
            cmd.ExecuteNonQuery();
        }
        for (int i = 1; i <= 5000; i++)
        {
            cmd.CommandText = "INSERT INTO orders VALUES (@id,@cust,@date,@status,0)";
            cmd.Parameters.Clear();
            cmd.Parameters.AddWithValue("@id",     i);
            cmd.Parameters.AddWithValue("@cust",   1 + i % 1000);
            cmd.Parameters.AddWithValue("@date",   $"2024-{(i % 12) + 1:D2}-{(i % 28) + 1:D2}");
            cmd.Parameters.AddWithValue("@status", statuses[i % 4]);
            cmd.ExecuteNonQuery();
        }
        for (int i = 1; i <= 20000; i++)
        {
            cmd.CommandText = "INSERT INTO order_items VALUES (@id,@order,@prod,@qty,@price)";
            cmd.Parameters.Clear();
            cmd.Parameters.AddWithValue("@id",    i);
            cmd.Parameters.AddWithValue("@order", 1 + i % 5000);
            cmd.Parameters.AddWithValue("@prod",  1 + i % 500);
            cmd.Parameters.AddWithValue("@qty",   1 + i % 5);
            cmd.Parameters.AddWithValue("@price", Math.Round(10 + (i % 100) * 1.2, 2));
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    // =========================================================================
    // PROBLEM A  –  INEFFICIENT LOOPS
    // =========================================================================

    /// <summary>
    /// BUG A-1: Processes orders one at a time inside a foreach loop.
    /// Each iteration opens a NEW SqliteConnection and fires a separate query.
    /// O(n) connections + O(n) queries + C# arithmetic instead of SQL SUM.
    /// </summary>
    public static Dictionary<int, double> CalculateOrderTotals(List<int> orderIds)
    {
        var totals = new Dictionary<int, double>();

        foreach (int orderId in orderIds)                       // loop over every order
        {
            using var conn = GetConnection();                   // BUG: new connection per iteration
            using var cmd  = conn.CreateCommand();
            cmd.CommandText =
                "SELECT quantity, unit_price FROM order_items WHERE order_id = @id";
            cmd.Parameters.AddWithValue("@id", orderId);

            double total = 0;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                total += reader.GetInt32(0) * reader.GetDouble(1); // BUG: C# math, not SQL SUM

            totals[orderId] = total;
        }

        return totals;
    }

    /// <summary>
    /// BUG A-2: Builds a report by string concatenation (+=) inside a loop.
    /// Because string is immutable in .NET, each += allocates a new string
    /// and copies all previous content → O(n²) allocations and copies.
    /// </summary>
    public static string BuildStatusReport(
        List<(int OrderId, string Status, double Total)> orders)
    {
        string report = "";                                     // BUG: immutable string reassigned each time

        foreach (var o in orders)
        {
            report += $"Order {o.OrderId}: ";                  // BUG: new string object every iteration
            report += $"status={o.Status}, ";
            report += $"total={o.Total:F2}\n";
        }

        return report;
    }

    /// <summary>
    /// BUG A-3: Nested O(n × m) loop to join order items to the product catalog.
    /// For 20 000 items × 500 products = 10 000 000 comparisons per call.
    /// </summary>
    public static List<(int ItemId, int ProductId, string ProductName, string Category)>
        FindMatchingProducts(
            List<(int ItemId, int ProductId)> orderItems,
            List<(int ProductId, string Name, string Category)> catalog)
    {
        var enriched = new List<(int, int, string, string)>();

        foreach (var item in orderItems)                        // O(n) outer loop
        {
            foreach (var product in catalog)                    // BUG: O(m) full scan per item
            {
                if (item.ProductId == product.ProductId)
                {
                    enriched.Add((item.ItemId, item.ProductId, product.Name, product.Category));
                    break;                                      // still O(n × m) worst case
                }
            }
        }

        return enriched;
    }

    /// <summary>
    /// BUG A-4: Issues one UPDATE statement per order, each wrapped in its own
    /// transaction. Each Commit() flushes the SQLite WAL to disk.
    /// n orders → n WAL flushes → n disk syncs.
    /// </summary>
    public static int ApplyBulkDiscount(List<int> orderIds, double discount)
    {
        int updated = 0;
        using var conn = GetConnection();
        using var cmd  = conn.CreateCommand();

        foreach (int orderId in orderIds)                       // n individual UPDATEs
        {
            using var tx = conn.BeginTransaction();             // BUG: transaction inside loop
            cmd.Transaction = tx;
            cmd.CommandText =
                "UPDATE orders SET total = total * @mult WHERE order_id = @id";
            cmd.Parameters.Clear();
            cmd.Parameters.AddWithValue("@mult", 1 - discount);
            cmd.Parameters.AddWithValue("@id",   orderId);
            cmd.ExecuteNonQuery();
            tx.Commit();                                        // BUG: disk flush per iteration
            updated++;
        }

        return updated;
    }

    // =========================================================================
    // PROBLEM B  –  REDUNDANT DATABASE CALLS
    // =========================================================================

    /// <summary>
    /// BUG B-1: N+1 pattern — 3 separate queries for one logical record.
    /// Fetches order row, then uses the customer_id result to fetch the customer,
    /// then fetches order items — three sequential round-trips.
    /// </summary>
    public static (object?[] Order, object?[] Customer, List<object?[]> Items)
        GetOrderWithCustomer(int orderId)
    {
        using var conn = GetConnection();
        using var cmd  = conn.CreateCommand();

        // round-trip 1
        cmd.CommandText = "SELECT * FROM orders WHERE order_id = @id";
        cmd.Parameters.AddWithValue("@id", orderId);
        var order = ReadFirstRow(cmd);

        // round-trip 2 — depends on result of round-trip 1
        cmd.CommandText = "SELECT * FROM customers WHERE customer_id = @cid";
        cmd.Parameters.Clear();
        cmd.Parameters.AddWithValue("@cid", order[1]);          // BUG: chained sequential query
        var customer = ReadFirstRow(cmd);

        // round-trip 3
        cmd.CommandText = "SELECT * FROM order_items WHERE order_id = @id";
        cmd.Parameters.Clear();
        cmd.Parameters.AddWithValue("@id", orderId);
        var items = ReadAllRows(cmd);

        return (order, customer, items);
    }

    /// <summary>
    /// BUG B-2: Queries stock for one product at a time — one SELECT per product,
    /// each on a brand-new connection. With 100 products: 100 connections + 100 queries.
    /// </summary>
    public static Dictionary<int, int> GetProductStock(List<int> productIds)
    {
        var stock = new Dictionary<int, int>();

        foreach (int pid in productIds)                         // BUG: n separate SELECT statements
        {
            using var conn = GetConnection();                   // BUG: new connection per product
            using var cmd  = conn.CreateCommand();
            cmd.CommandText = "SELECT stock FROM products WHERE product_id = @id";
            cmd.Parameters.AddWithValue("@id", pid);
            var result = cmd.ExecuteScalar();
            stock[pid] = result is long s ? (int)s : 0;
        }

        return stock;
    }

    /// <summary>
    /// BUG B-3: SELECT * for every order; product row re-fetched for every order item.
    /// The same product can be queried dozens of times if it appears in multiple orders.
    /// </summary>
    public static List<(int OrderId, string Status, string Product, int Qty)>
        ProcessOrders(List<int> orderIds)
    {
        var result = new List<(int, string, string, int)>();

        foreach (int orderId in orderIds)
        {
            using var conn = GetConnection();
            using var cmd  = conn.CreateCommand();

            cmd.CommandText = "SELECT * FROM orders WHERE order_id = @id"; // BUG: SELECT *
            cmd.Parameters.AddWithValue("@id", orderId);
            var order = ReadFirstRow(cmd);

            cmd.CommandText = "SELECT * FROM order_items WHERE order_id = @id";
            cmd.Parameters.Clear();
            cmd.Parameters.AddWithValue("@id", orderId);
            var items = ReadAllRows(cmd);

            foreach (var item in items)
            {
                // BUG: product re-fetched per item — same product queried repeatedly
                cmd.CommandText = "SELECT * FROM products WHERE product_id = @pid";
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("@pid", item[2]);
                var product = ReadFirstRow(cmd);

                result.Add((
                    orderId,
                    order[3]?.ToString() ?? "",
                    product[1]?.ToString() ?? "",
                    Convert.ToInt32(item[3])
                ));
            }
        }

        return result;
    }

    /// <summary>
    /// BUG B-4: One SELECT per product to check stock level.
    /// The threshold comparison is done in C# after fetching each row individually.
    /// </summary>
    public static List<int> CheckInventory(List<int> productIds, int requiredQty)
    {
        var lowStock = new List<int>();

        foreach (int pid in productIds)                         // BUG: n separate SELECT statements
        {
            using var conn = GetConnection();                   // BUG: new connection per product
            using var cmd  = conn.CreateCommand();
            cmd.CommandText = "SELECT stock FROM products WHERE product_id = @id";
            cmd.Parameters.AddWithValue("@id", pid);
            var result = cmd.ExecuteScalar();
            int stock  = result is long s ? (int)s : 0;
            if (stock < requiredQty)
                lowStock.Add(pid);                              // BUG: C# filter, not SQL WHERE
        }

        return lowStock;
    }

    // =========================================================================
    // PROBLEM C  –  UNOPTIMIZED I/O OPERATIONS
    // =========================================================================

    /// <summary>
    /// BUG C-1: Opens the CSV file once per order row; fetches one row per DB query.
    /// n file open/write/close syscalls + n DB round-trips.
    /// </summary>
    public static void ExportOrdersToCsv(List<int> orderIds)
    {
        foreach (int orderId in orderIds)
        {
            using var conn = GetConnection();                   // BUG: new connection per order
            using var cmd  = conn.CreateCommand();
            cmd.CommandText =
                "SELECT order_id, customer_id, order_date, status, total " +
                "FROM orders WHERE order_id = @id";
            cmd.Parameters.AddWithValue("@id", orderId);

            using var reader = cmd.ExecuteReader();
            if (reader.Read())
            {
                string line = $"{reader[0]},{reader[1]},{reader[2]},{reader[3]},{reader[4]}";
                File.AppendAllText(ExportPath, line + "\n"); // BUG: file opened per row
            }
        }
    }

    /// <summary>
    /// BUG C-2: Opens the log file and writes one line per event.
    /// File.AppendAllText opens, writes, flushes, and closes on every call.
    /// For 500 events: 500 open + 500 write + 500 close syscalls.
    /// </summary>
    public static void LogEvents(List<string> events)
    {
        foreach (string ev in events)
        {
            string timestamp = DateTime.Now.ToString("o");
            File.AppendAllText(LogPath, $"[{timestamp}] {ev}\n"); // BUG: open/close per event
        }
    }

    /// <summary>
    /// BUG C-3: Loads all product columns for all rows into memory,
    /// even when the caller only needs a specific category subset.
    /// </summary>
    public static List<(int Id, string Name, string Category, double Price, int Stock)>
        LoadProductCatalog()
    {
        using var conn = GetConnection();
        using var cmd  = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM products"; // BUG: SELECT * loads all columns + all rows

        var catalog = new List<(int, string, string, double, int)>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            catalog.Add((
                reader.GetInt32(0), reader.GetString(1),
                reader.GetString(2), reader.GetDouble(3), reader.GetInt32(4)
            ));

        return catalog;
    }

    /// <summary>
    /// BUG C-4: Builds the entire daily report as one in-memory string
    /// before writing it. Peak memory = existing report size + new string copy.
    /// Also omits an explicit encoding, risking platform-dependent behaviour.
    /// </summary>
    public static void GenerateDailyReport(string date)
    {
        using var conn = GetConnection();
        using var cmd  = conn.CreateCommand();
        cmd.CommandText =
            "SELECT order_id, status, total FROM orders WHERE order_date = @date";
        cmd.Parameters.AddWithValue("@date", date);
        var rows = ReadAllRows(cmd);

        // BUG: entire report built as one giant string in RAM before writing
        string report  = $"=== Daily Report for {date} ===\n";
        report += $"Total orders: {rows.Count}\n\n";
        foreach (var row in rows)
            report += $"  Order {row[0],6}: {row[1],-12}  ${Convert.ToDouble(row[2]),10:F2}\n";
        report += $"\nGenerated at: {DateTime.Now:o}\n";

        File.WriteAllText(ReportPath, report); // BUG: no explicit Encoding.UTF8
    }

    /// <summary>
    /// BUG C-5: Serialises each order as a separate JSON file.
    /// 200 orders → 200 files, 200 File.WriteAllText calls, 200 filesystem inodes.
    /// </summary>
    public static void SaveProcessedOrders(
        List<(int OrderId, string Status, double Total)> orders)
    {
        Directory.CreateDirectory("order_archive");
        foreach (var o in orders)
        {
            string path    = Path.Combine("order_archive", $"order_{o.OrderId}.json");
            string content = $$"""{"order_id":{{o.OrderId}},"status":"{{o.Status}}","total":{{o.Total}}}""";
            File.WriteAllText(path, content); // BUG: one file per order
        }
    }

    // =========================================================================
    // BENCHMARK RUNNER
    // =========================================================================

    public static void RunBenchmark()
    {
        Console.WriteLine("=== WarehouseX Unoptimized Benchmark ===\n");
        BootstrapDb();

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

        Console.WriteLine("\nUnoptimized benchmark complete.\n");
    }

    // =========================================================================
    // Private helpers
    // =========================================================================

    private static object?[] ReadFirstRow(SqliteCommand cmd)
    {
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return [];
        var row = new object?[reader.FieldCount];
        reader.GetValues(row!);
        return row;
    }

    private static List<object?[]> ReadAllRows(SqliteCommand cmd)
    {
        var list = new List<object?[]>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var row = new object?[reader.FieldCount];
            reader.GetValues(row!);
            list.Add(row);
        }
        return list;
    }
}
