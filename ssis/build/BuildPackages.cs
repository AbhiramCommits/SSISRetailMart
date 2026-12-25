// Builds the five SSIS packages and the deployable project with Microsoft's SSIS object model.
//
//     BuildPackages.exe <connection string> <landing folder> <output folder>
//
// The packages are code here because the designer's XML is unreadable in a diff. SQL Server must be
// running with the RetailMart schema, since SSIS reads the column types from it while building.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.SqlServer.Dts.Pipeline.Wrapper;
using Microsoft.SqlServer.Dts.Runtime;
using Rt = Microsoft.SqlServer.Dts.Runtime.Wrapper;

static class BuildPackages
{
    static readonly Application App = new Application();
    static Project project;
    static string connection, landing;

    static int Main(string[] args)
    {
        connection = args[0];
        landing = args[1];
        string output = args[2];
        string ispac = Path.Combine(output, "RetailMart.ispac");
        File.Delete(ispac);
        using (project = Project.CreateProject(ispac))
        {
            project.Name = "RetailMart";
            project.ProtectionLevel = DTSProtectionLevel.DontSaveSensitive;
            Parameter("BatchId", TypeCode.Int64, 0L, "Identifies one load in every staging and audit table");
            Parameter("LandingPath", TypeCode.String, landing, "Folder with the source files. SQL Server must be able to read it");
            Parameter("WarehouseConnection", TypeCode.String, connection, "OLE DB connection string of the warehouse");
            foreach (Package package in new[] { Stores(), Products(), Sales(), Dimensions(), Facts() })
            {
                DTSExecResult valid = package.Validate(null, null, null, null);
                foreach (DtsError error in package.Errors) Console.WriteLine(package.Name + ": " + error.Description.Trim());
                Console.WriteLine(package.Name + ": " + valid);
                if (valid != DTSExecResult.Success) return 1;
                App.SaveToXml(Path.Combine(output, "packages", package.Name + ".dtsx"), package, null);
            }
            project.Save();
        }
        // What counts is the saved project, so read it back.
        using (Project saved = Project.OpenProject(ispac))
        {
            foreach (PackageItem item in saved.PackageItems)
            {
                DTSExecResult valid = item.Package.Validate(null, null, null, null);
                foreach (DtsError error in item.Package.Errors) Console.WriteLine(item.StreamName + ": " + error.Description.Trim());
                Console.WriteLine(item.StreamName + ": " + valid + " after saving");
                if (valid != DTSExecResult.Success) return 1;
            }
        }
        return 0;
    }

    // ------------------------------------------------------------------ packages

    static Package Stores()
    {
        Package package = NewPackage("LoadStores", "Fixed-width store file into stg.stores_raw");
        // One wide column per line. A fixed-width connection would misread every line after a line of the wrong length.
        ConnectionManager file = FlatFile(package, "Stores file", "@[$Project::LandingPath] + \"\\\\stores.txt\"", false, "\n",
            new[] { Col("line", 1000) });
        MainPipe pipe = Batch(package, "stg.stores_raw", (container, name) => DataFlow(container, name));

        var source = FlatFileSource(pipe, "Stores file", file);
        var length = Split(pipe, "Check line length", source.Output, "Wrong length", "LEN([line]) != 71");
        var parse = Derive(pipe, "Split into columns", length.Default, false,
            Str("store_code", 50, "SUBSTRING([line],1,6)"),
            Str("store_name", 200, "SUBSTRING([line],7,40)"),
            Str("region", 100, "SUBSTRING([line],47,12)"),
            Str("country", 50, "SUBSTRING([line],59,3)"),
            Str("open_date_raw", 50, "SUBSTRING([line],62,10)"));
        var clean = Derive(pipe, "Clean and convert", parse.Output, true,
            Str("clean_store_code", 50, "TRIM(UPPER([store_code]))"),
            Str("clean_store_name", 200, "TRIM(UPPER([store_name]))"),
            Str("clean_region", 100, "TRIM([region])"),
            new Derived("open_date", Rt.DataType.DT_DBDATE, 0, 0, 0, "(DT_DBDATE)[open_date_raw]"));
        var region = Split(pipe, "Check region", clean.Output, "No region", "LEN([clean_region]) == 0");
        var tagged = Tag(pipe, region.Default, "\"stores.txt\"");
        Destination(pipe, "stg.stores_raw", tagged.Output);
        Reject(pipe, "Wrong length", length.Matched, 1001, "line length is not 71", "[line]");
        Reject(pipe, "Bad value", clean.Error, 2001, "open_date is not a date", "[line]");
        Reject(pipe, "No region", region.Matched, 3001, "region is empty", "[line]");
        return package;
    }

    static Package Products()
    {
        Package package = NewPackage("LoadProductsRest", "Product master and change feed (JSON) into stg.products_raw");
        Variable current = package.Variables.Add("CurrentFile", false, "User", Path.Combine(landing, "products_page_001.json"));
        MainPipe pipe = Batch(package, "stg.products_raw", FileLoop(current, "product*.json"));
        // SSIS has no JSON source, so SQL Server reads each file and SSIS moves the rows.
        var source = SqlSource(pipe, "Product file", package, "ProductSql", @"
SELECT p.sku, p.name, p.category, p.subcategory, p.brand, p.list_price, p.is_active,
    CAST(COALESCE(p.effective_date, '2024-01-01') AS DATE) AS effective_date,
    CONVERT(CHAR(64), HASHBYTES('SHA2_256', CONCAT_WS('|', TRIM(p.name), TRIM(p.category), TRIM(p.subcategory),
        TRIM(p.brand), p.list_price, p.is_active)), 2) AS row_hash
FROM OPENROWSET(BULK '{file}', SINGLE_CLOB) AS f
CROSS APPLY OPENJSON(COALESCE(JSON_QUERY(f.BulkColumn, '$.items'), JSON_QUERY(f.BulkColumn, '$.changes'))) WITH (
    sku VARCHAR(50), name VARCHAR(200), category VARCHAR(100), subcategory VARCHAR(100), brand VARCHAR(100),
    list_price VARCHAR(50), is_active VARCHAR(10), effective_date VARCHAR(50)) AS p");
        Destination(pipe, "stg.products_raw", Tag(pipe, source.Output, FileName).Output);
        return package;
    }

    static Package Sales()
    {
        Package package = NewPackage("LoadSalesCsv", "Daily sales files into stg.sales_raw");
        Variable current = package.Variables.Add("CurrentFile", false, "User", Path.Combine(landing, "sales_20240101.csv"));
        ConnectionManager file = FlatFile(package, "Sales file", "@[User::CurrentFile]", true, "\r\n", new[] {
            Col("txn_id", 50), Col("txn_ts", 50), Col("store_code", 50), Col("sku", 50),
            Col("qty_raw", 50), Col("unit_price_raw", 50), Col("discount_pct_raw", 50), Col("channel", 50) });
        MainPipe pipe = Batch(package, "stg.sales_raw", FileLoop(current, "sales_*.csv"));

        const string Raw = "\"txn_id=\" + [txn_id] + \", store_code=\" + [store_code] + \", sku=\" + [sku] + \", qty=\" + [qty_raw]"
            + " + \", unit_price=\" + [unit_price_raw] + \", discount_pct=\" + [discount_pct_raw]";
        var source = FlatFileSource(pipe, "Sales file", file);
        var convert = Derive(pipe, "Convert", source.Output, true,
            new Derived("txn_ts_raw", Rt.DataType.DT_STR, 50, 0, 0, "[txn_ts]"),
            new Derived("qty", Rt.DataType.DT_I4, 0, 0, 0, "(DT_I4)[qty_raw]"),
            new Derived("unit_price", Rt.DataType.DT_NUMERIC, 0, 18, 4, "(DT_NUMERIC,18,4)[unit_price_raw]"),
            new Derived("discount_pct", Rt.DataType.DT_NUMERIC, 0, 9, 4, "(DT_NUMERIC,9,4)[discount_pct_raw]"),
            new Derived("txn_date", Rt.DataType.DT_DBTIMESTAMP, 0, 0, 0, "(DT_DBTIMESTAMP)[txn_ts]"));
        var price = Split(pipe, "Check price", convert.Output, "Negative price", "[unit_price] < 0");
        var product = Lookup(pipe, "Known product", price.Default, "SELECT DISTINCT sku FROM stg.products_raw", "sku");
        var store = Lookup(pipe, "Known store", product.Output, "SELECT DISTINCT store_code FROM stg.stores_raw", "store_code");
        var amounts = Derive(pipe, "Gross amount", store.Output, false,
            new Derived("date_key", Rt.DataType.DT_I4, 0, 0, 0, "YEAR([txn_date]) * 10000 + MONTH([txn_date]) * 100 + DAY([txn_date])"),
            new Derived("gross_amount", Rt.DataType.DT_NUMERIC, 0, 18, 4, "(DT_NUMERIC,18,4)([qty] * [unit_price])"));
        var discount = Derive(pipe, "Discount", amounts.Output, false,
            new Derived("discount_amount", Rt.DataType.DT_NUMERIC, 0, 18, 4, "(DT_NUMERIC,18,4)([gross_amount] * [discount_pct] / 100)"));
        var net = Derive(pipe, "Net amount", discount.Output, false,
            new Derived("net_amount", Rt.DataType.DT_NUMERIC, 0, 18, 4, "(DT_NUMERIC,18,4)([gross_amount] - [discount_amount])"));
        Destination(pipe, "stg.sales_raw", Tag(pipe, net.Output, FileName).Output);
        Reject(pipe, "Bad line", source.Error, 1002, "line does not fit the columns", "(DT_STR,4000,1252)[Flat File Source Error Output Column]");
        Reject(pipe, "Bad value", convert.Error, 2001, "a number or date cannot be converted", Raw);
        Reject(pipe, "Negative price", price.Matched, 3001, "unit_price is negative", Raw);
        Reject(pipe, "Unknown product", product.NoMatch, 3002, "sku is not in the product file", Raw);
        Reject(pipe, "Unknown store", store.NoMatch, 3003, "store_code is not in the store file", Raw);
        return package;
    }

    static Package Dimensions()
    {
        Package package = NewPackage("LoadDimensions", "Store dimension (Type 1), then product dimension (Type 2)");
        Procedures(package, "dw.sp_load_dim_store", "dw.sp_load_dim_product_scd2");
        return package;
    }

    static Package Facts()
    {
        Package package = NewPackage("LoadFactSales", "New sales into the fact table, inventory snapshot, then row counts and checksums");
        Procedures(package, "dw.sp_load_fact_sales_incremental", "dw.sp_build_inventory_snapshot", "audit.sp_record_row_counts", "audit.sp_record_checksums");
        return package;
    }

    // ------------------------------------------------------------------ control flow

    static void Parameter(string name, TypeCode type, object value, string description)
    {
        Parameter parameter = project.Parameters.Add(name, type);
        parameter.Value = value;
        parameter.Description = description;
    }

    static Package NewPackage(string name, string description)
    {
        var package = new Package { Name = name, Description = description, ProtectionLevel = DTSProtectionLevel.DontSaveSensitive };
        package.CreatorName = "RetailMart";
        package.CreatorComputerName = "build";
        project.PackageItems.Add(package, name + ".dtsx");
        ConnectionManager warehouse = package.Connections.Add("OLEDB");
        warehouse.Name = "RetailMart";
        warehouse.ConnectionString = connection;
        warehouse.SetExpression("ConnectionString", "@[$Project::WarehouseConnection]");
        return package;
    }

    static TaskHost Sql(Executables container, string name, string expression)
    {
        var task = (TaskHost)container.Add("STOCK:SQLTask");
        task.Name = name;
        task.Properties["Connection"].SetValue(task, "RetailMart");
        task.SetExpression("SqlStatementSource", expression);
        return task;
    }

    const string BatchText = "(DT_WSTR,20)@[$Project::BatchId]";

    static void OnErrorCloseBatch(Package package)
    {
        var handler = (DtsEventHandler)package.EventHandlers.Add("OnError");
        Sql(handler.Executables, "Close batch as failed",
            "\"EXEC audit.sp_end_batch @batch_id=\" + " + BatchText + " + \", @package_name='" + package.Name + "', @status='FAILED'\"");
    }

    static TaskHost StartBatch(Package package)
    {
        OnErrorCloseBatch(package);
        return Sql(package.Executables, "Start batch",
            "\"EXEC audit.sp_start_batch @batch_id=\" + " + BatchText + " + \", @package_name='" + package.Name + "'\"");
    }

    // Start batch -> load -> close the batch with the number of rows that arrived and were rejected.
    static MainPipe Batch(Package package, string table, Func<Executables, string, Tuple<TaskHost, Executable>> load)
    {
        TaskHost start = StartBatch(package);
        Tuple<TaskHost, Executable> flow = load(package.Executables, "Load staging table");
        TaskHost end = Sql(package.Executables, "Close batch",
            "\"DECLARE @b BIGINT=\" + " + BatchText + " + \", @ok BIGINT, @bad BIGINT, @all BIGINT; "
            + "SELECT @ok=COUNT_BIG(*) FROM " + table + " WHERE batch_id=@b; "
            + "SELECT @bad=COUNT_BIG(*) FROM audit.failed_rows WHERE batch_id=@b AND package_name='" + package.Name + "'; SET @all=@ok+@bad; "
            + "EXEC audit.sp_end_batch @batch_id=@b, @package_name='" + package.Name + "', @status='SUCCESS', "
            + "@rows_read=@all, @rows_inserted=@ok, @rows_rejected=@bad\"");
        package.PrecedenceConstraints.Add(start, flow.Item2);
        package.PrecedenceConstraints.Add(flow.Item2, end);
        return (MainPipe)flow.Item1.InnerObject;
    }

    // Runs the data flow once for each file, with the file's path in a variable.
    static Func<Executables, string, Tuple<TaskHost, Executable>> FileLoop(Variable current, string pattern)
    {
        return (container, name) =>
        {
            var loop = (ForEachLoop)container.Add("STOCK:FOREACHLOOP");
            loop.Name = "For each file";
            loop.ForEachEnumerator = App.ForEachEnumeratorInfos["Foreach File Enumerator"].CreateNew();
            loop.ForEachEnumerator.Properties["FileSpec"].SetValue(loop.ForEachEnumerator, pattern);
            loop.ForEachEnumerator.Properties["FileNameRetrieval"].SetValue(loop.ForEachEnumerator, 0);
            loop.ForEachEnumerator.Properties["Directory"].SetValue(loop.ForEachEnumerator, landing);
            loop.ForEachEnumerator.SetExpression("Directory", "@[$Project::LandingPath]");
            ForEachVariableMapping mapping = loop.VariableMappings.Add();
            mapping.VariableName = current.QualifiedName;
            mapping.ValueIndex = 0;
            return Tuple.Create(DataFlow(loop.Executables, name).Item1, (Executable)loop);
        };
    }

    // The file's name without its folder.
    const string FileName = "RIGHT(@[User::CurrentFile], FINDSTRING(REVERSE(@[User::CurrentFile]), \"\\\\\", 1) - 1)";

    static void Procedures(Package package, params string[] names)
    {
        Executable previous = StartBatch(package);
        foreach (string name in names)
        {
            TaskHost task = Sql(package.Executables, name.Substring(name.IndexOf('.') + 1), "\"EXEC " + name + " @batch_id=\" + " + BatchText);
            package.PrecedenceConstraints.Add(previous, task);
            previous = task;
        }
        TaskHost end = Sql(package.Executables, "Close batch",
            "\"EXEC audit.sp_end_batch @batch_id=\" + " + BatchText + " + \", @package_name='" + package.Name + "', @status='SUCCESS'\"");
        package.PrecedenceConstraints.Add(previous, end);
    }

    static Tuple<TaskHost, Executable> DataFlow(Executables container, string name)
    {
        var task = (TaskHost)container.Add("STOCK:PipelineTask");
        task.Name = name;
        return Tuple.Create(task, (Executable)task);
    }

    // ------------------------------------------------------------------ flat files

    struct FileColumn { public string Name; public int Width; }

    static FileColumn Col(string name, int width) { return new FileColumn { Name = name, Width = width }; }

    static ConnectionManager FlatFile(Package package, string name, string path, bool header, string rowEnd, FileColumn[] columns)
    {
        ConnectionManager manager = package.Connections.Add("FLATFILE");
        manager.Name = name;
        manager.SetExpression("ConnectionString", path);
        manager.Properties["Format"].SetValue(manager, "Delimited");
        manager.Properties["ColumnNamesInFirstDataRow"].SetValue(manager, header);
        manager.Properties["HeaderRowDelimiter"].SetValue(manager, rowEnd);
        manager.Properties["TextQualifier"].SetValue(manager, header ? "\"" : "<none>");
        manager.Properties["CodePage"].SetValue(manager, 1252);
        var file = (Rt.IDTSConnectionManagerFlatFile100)manager.InnerObject;
        for (int i = 0; i < columns.Length; i++)
        {
            Rt.IDTSConnectionManagerFlatFileColumn100 column = file.Columns.Add();
            column.ColumnType = "Delimited";
            column.ColumnDelimiter = i == columns.Length - 1 ? rowEnd : ",";
            column.DataType = Rt.DataType.DT_STR;
            column.MaximumWidth = columns[i].Width;
            column.TextQualified = header;
            ((Rt.IDTSName100)column).Name = columns[i].Name;
        }
        return manager;
    }

    // ------------------------------------------------------------------ data flow components

    class Node
    {
        public IDTSComponentMetaData100 Meta;
        public CManagedComponentWrapper Design;
        public IDTSOutput100 Output, Error, Default, Matched, NoMatch;
    }

    class Derived
    {
        public string Name, Expression;
        public Rt.DataType Type;
        public int Length, Precision, Scale;
        public Derived(string name, Rt.DataType type, int length, int precision, int scale, string expression)
        { Name = name; Type = type; Length = length; Precision = precision; Scale = scale; Expression = expression; }
    }

    static Derived Str(string name, int length, string expression)
    { return new Derived(name, Rt.DataType.DT_STR, length, 0, 0, "(DT_STR," + length + ",1252)(" + expression + ")"); }

    static Derived Wstr(string name, int length, string expression)
    { return new Derived(name, Rt.DataType.DT_WSTR, length, 0, 0, "(DT_WSTR," + length + ")(" + expression + ")"); }

    static Node Add(MainPipe pipe, string classId, string name, IDTSOutput100 from, ConnectionManager manager = null)
    {
        IDTSComponentMetaData100 meta = pipe.ComponentMetaDataCollection.New();
        meta.ComponentClassID = classId;
        CManagedComponentWrapper design = meta.Instantiate();
        design.ProvideComponentProperties();
        meta.Name = name;
        if (manager != null)
        {
            meta.RuntimeConnectionCollection[0].ConnectionManager = DtsConvert.GetExtendedInterface(manager);
            meta.RuntimeConnectionCollection[0].ConnectionManagerID = manager.ID;
        }
        if (from != null) pipe.PathCollection.New().AttachPathAndPropagateNotifications(from, meta.InputCollection[0]);
        var node = new Node { Meta = meta, Design = design };
        foreach (IDTSOutput100 output in meta.OutputCollection)
        {
            if (output.IsErrorOut) node.Error = output;
            else if (node.Output == null) node.Output = output;
        }
        return node;
    }

    static void ReadMetadata(Node node)
    {
        node.Design.AcquireConnections(null);
        node.Design.ReinitializeMetaData();
        node.Design.ReleaseConnections();
    }

    static ConnectionManager warehouse { get { return currentPackage().Connections["RetailMart"]; } }
    static Package currentPackage() { return project.PackageItems[project.PackageItems.Count - 1].Package; }

    static Node FlatFileSource(MainPipe pipe, string name, ConnectionManager file)
    {
        Node node = Add(pipe, "Microsoft.FlatFileSource", name, null, file);
        ReadMetadata(node);
        foreach (IDTSOutputColumn100 column in node.Output.OutputColumnCollection)
        {
            column.ErrorRowDisposition = DTSRowDisposition.RD_RedirectRow;
            column.TruncationRowDisposition = DTSRowDisposition.RD_RedirectRow;
        }
        return node;
    }

    static Node SqlSource(MainPipe pipe, string name, Package package, string variable, string sql)
    {
        // The statement holds the path of the current file, so it is an expression on a variable.
        Variable statement = package.Variables.Add(variable, false, "User", "");
        string text = sql.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "").Replace("\n", " ");
        statement.EvaluateAsExpression = true;
        statement.Expression = "\"" + text.Replace("{file}", "\" + @[User::CurrentFile] + \"") + "\"";
        Node node = Add(pipe, "Microsoft.OLEDBSource", name, null, warehouse);
        node.Design.SetComponentProperty("AccessMode", 3);
        node.Design.SetComponentProperty("SqlCommandVariable", statement.QualifiedName);
        ReadMetadata(node);
        return node;
    }

    static string Bind(Node node, IDTSOutput100 from, string expression)
    {
        // Every [column] an expression reads must be selected, and is stored by its lineage ID.
        IDTSVirtualInput100 available = node.Meta.InputCollection[0].GetVirtualInput();
        return Regex.Replace(expression, @"(?<!@)\[([^\]:$]+)\]", match =>
        {
            IDTSVirtualInputColumn100 column = available.VirtualInputColumnCollection[match.Groups[1].Value];
            if (column.UsageType == DTSUsageType.UT_IGNORED)
                node.Design.SetUsageType(node.Meta.InputCollection[0].ID, available, column.LineageID, DTSUsageType.UT_READONLY);
            return "#" + column.LineageID;
        });
    }

    static Node Derive(MainPipe pipe, string name, IDTSOutput100 from, bool redirect, params Derived[] columns)
    {
        Node node = Add(pipe, "Microsoft.DerivedColumn", name, from);
        foreach (Derived wanted in columns)
        {
            string bound = Bind(node, from, wanted.Expression);
            IDTSOutputColumn100 column = node.Output.OutputColumnCollection.New();
            column.Name = wanted.Name;
            column.SetDataTypeProperties(wanted.Type, wanted.Length, wanted.Precision, wanted.Scale, wanted.Type == Rt.DataType.DT_STR ? 1252 : 0);
            column.ExternalMetadataColumnID = 0;
            column.ErrorRowDisposition = redirect ? DTSRowDisposition.RD_RedirectRow : DTSRowDisposition.RD_FailComponent;
            column.TruncationRowDisposition = column.ErrorRowDisposition;
            IDTSCustomProperty100 property = column.CustomPropertyCollection.New();
            property.Name = "Expression";
            property.ContainsID = true;  // or the lineage IDs are not updated when the package is saved
            property.Value = bound;
            property = column.CustomPropertyCollection.New();
            property.Name = "FriendlyExpression";
            property.ContainsID = true;
            property.Value = wanted.Expression;
        }
        return node;
    }

    static Node Split(MainPipe pipe, string name, IDTSOutput100 from, string caseName, string expression)
    {
        Node node = Add(pipe, "Microsoft.ConditionalSplit", name, from);
        node.Default = node.Meta.OutputCollection.Cast<IDTSOutput100>().First(o => !o.IsErrorOut);
        string bound = Bind(node, from, expression);
        IDTSOutput100 output = node.Design.InsertOutput(DTSInsertPlacement.IP_BEFORE, node.Default.ID);
        output.Name = caseName;
        output.IsErrorOut = false;
        output.ErrorRowDisposition = DTSRowDisposition.RD_FailComponent;
        output.TruncationRowDisposition = DTSRowDisposition.RD_FailComponent;
        Set(output.CustomPropertyCollection, "EvaluationOrder", 0);
        Set(output.CustomPropertyCollection, "Expression", bound);
        Set(output.CustomPropertyCollection, "FriendlyExpression", expression);
        node.Matched = output;
        return node;
    }

    static void Set(IDTSCustomPropertyCollection100 properties, string name, object value)
    {
        foreach (IDTSCustomProperty100 property in properties)
            if (property.Name == name) { property.Value = value; return; }
        IDTSCustomProperty100 added = properties.New();
        added.Name = name;
        added.Value = value;
    }

    static Node Lookup(MainPipe pipe, string name, IDTSOutput100 from, string sql, string key)
    {
        Node node = Add(pipe, "Microsoft.Lookup", name, from, warehouse);
        node.Design.SetComponentProperty("SqlCommand", sql);
        node.Design.SetComponentProperty("CacheType", 0);
        node.Design.SetComponentProperty("NoMatchBehavior", 1);
        ReadMetadata(node);
        IDTSInput100 input = node.Meta.InputCollection[0];
        IDTSVirtualInput100 available = input.GetVirtualInput();
        IDTSVirtualInputColumn100 column = available.VirtualInputColumnCollection[key];
        IDTSInputColumn100 joined = node.Design.SetUsageType(input.ID, available, column.LineageID, DTSUsageType.UT_READONLY);
        node.Design.SetInputColumnProperty(input.ID, joined.ID, "JoinToReferenceColumn", key);
        node.Output = node.Meta.OutputCollection["Lookup Match Output"];
        node.NoMatch = node.Meta.OutputCollection["Lookup No Match Output"];
        return node;
    }

    // Columns that every staging row carries.
    static Node Tag(MainPipe pipe, IDTSOutput100 from, string sourceFile)
    {
        return Derive(pipe, "Add batch and file", from, false,
            new Derived("batch_id", Rt.DataType.DT_I8, 0, 0, 0, "@[$Project::BatchId]"),
            Wstr("source_file", 260, sourceFile),
            new Derived("is_valid", Rt.DataType.DT_BOOL, 0, 0, 0, "(DT_BOOL)1"));
    }

    static void Destination(MainPipe pipe, string table, IDTSOutput100 from, string name = null)
    {
        Node node = Add(pipe, "Microsoft.OLEDBDestination", name ?? "Insert into " + table.Substring(table.IndexOf('.') + 1), from, warehouse);
        node.Design.SetComponentProperty("AccessMode", 3);
        node.Design.SetComponentProperty("OpenRowset", "[" + table.Replace(".", "].[") + "]");
        node.Design.SetComponentProperty("FastLoadOptions", "CHECK_CONSTRAINTS");
        ReadMetadata(node);
        IDTSInput100 input = node.Meta.InputCollection[0];
        IDTSVirtualInput100 available = input.GetVirtualInput();
        foreach (IDTSVirtualInputColumn100 column in available.VirtualInputColumnCollection)
        {
            foreach (IDTSExternalMetadataColumn100 target in input.ExternalMetadataColumnCollection)
            {
                if (target.Name != column.Name) continue;
                IDTSInputColumn100 selected = node.Design.SetUsageType(input.ID, available, column.LineageID, DTSUsageType.UT_READONLY);
                node.Design.MapInputColumn(input.ID, selected.ID, target.ID);
            }
        }
    }

    static void Reject(MainPipe pipe, string name, IDTSOutput100 from, int code, string reason, string raw)
    {
        Node node = Derive(pipe, name + ", describe", from, false,
            new Derived("batch_id", Rt.DataType.DT_I8, 0, 0, 0, "@[$Project::BatchId]"),
            Str("package_name", 200, "@[System::PackageName]"),
            Str("component", 200, "\"" + from.Component.Name + "\""),
            new Derived("error_code", Rt.DataType.DT_I4, 0, 0, 0, code.ToString()),
            Wstr("raw_row", 4000, raw),
            Wstr("error_description", 1000, "\"" + reason + "\""));
        Destination(pipe, "audit.failed_rows", node.Output, name + ", keep");
    }
}
