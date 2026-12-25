/* Environment, parameter bindings and a nightly SQL Server Agent job for the deployed project.
   run_real_ssis.ps1 -Step Deploy fills in {landing} and {connection}. */
USE SSISDB;
GO
IF NOT EXISTS (SELECT 1 FROM catalog.environments e JOIN catalog.folders f ON f.folder_id = e.folder_id
               WHERE f.name = N'RetailMart' AND e.name = N'Test')
    EXEC catalog.create_environment N'RetailMart', N'Test', N'Settings for the test server';

IF EXISTS (SELECT 1 FROM catalog.environment_variables v JOIN catalog.environments e ON e.environment_id = v.environment_id WHERE e.name = N'Test')
BEGIN
    EXEC catalog.delete_environment_variable N'RetailMart', N'Test', N'LandingPath';
    EXEC catalog.delete_environment_variable N'RetailMart', N'Test', N'WarehouseConnection';
END
EXEC catalog.create_environment_variable N'RetailMart', N'Test', N'LandingPath', N'String', 0, N'{landing}', N'Source files';
EXEC catalog.create_environment_variable N'RetailMart', N'Test', N'WarehouseConnection', N'String', 0, N'{connection}', N'Warehouse';

IF NOT EXISTS (SELECT 1 FROM catalog.environment_references WHERE environment_name = N'Test')
BEGIN
    DECLARE @reference BIGINT;
    EXEC catalog.create_environment_reference N'RetailMart', N'RetailMart', N'Test', 'R', NULL, @reference OUTPUT;
END
EXEC catalog.set_object_parameter_value 20, N'RetailMart', N'RetailMart', N'LandingPath', N'LandingPath', NULL, 'R';
EXEC catalog.set_object_parameter_value 20, N'RetailMart', N'RetailMart', N'WarehouseConnection', N'WarehouseConnection', NULL, 'R';
GO
/* Runs the five packages in order from the catalog, all with one batch ID. The next one starts only after a success. */
USE RetailMart;
GO
CREATE OR ALTER PROCEDURE audit.sp_run_ssis_batch
    @batch_id BIGINT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;  -- stop at the first error
    SET @batch_id = ISNULL(@batch_id, CONVERT(BIGINT, FORMAT(SYSUTCDATETIME(), 'yyyyMMddHHmmss')));
    DECLARE @reference BIGINT, @execution BIGINT, @status INT, @step INT = 1, @package NVARCHAR(260), @message NVARCHAR(400);
    SELECT @reference = reference_id FROM SSISDB.catalog.environment_references WHERE environment_name = N'Test';

    WHILE @step <= 5
    BEGIN
        SET @package = CHOOSE(@step, N'LoadStores.dtsx', N'LoadProductsRest.dtsx', N'LoadSalesCsv.dtsx', N'LoadDimensions.dtsx', N'LoadFactSales.dtsx');
        EXEC SSISDB.catalog.create_execution @folder_name = N'RetailMart', @project_name = N'RetailMart', @package_name = @package,
            @reference_id = @reference, @execution_id = @execution OUTPUT;
        EXEC SSISDB.catalog.set_execution_parameter_value @execution, 20, N'BatchId', @batch_id;
        EXEC SSISDB.catalog.set_execution_parameter_value @execution, 50, N'SYNCHRONIZED', 1;
        EXEC SSISDB.catalog.start_execution @execution;
        SELECT @status = status FROM SSISDB.catalog.executions WHERE execution_id = @execution;
        IF @status <> 7
        BEGIN
            SET @message = CONCAT(@package, N' failed, catalog execution ', @execution);
            THROW 50001, @message, 1;
        END
        SET @step += 1;
    END
END
GO
USE msdb;
GO
IF EXISTS (SELECT 1 FROM dbo.sysjobs WHERE name = N'RetailMart nightly load')
    EXEC dbo.sp_delete_job @job_name = N'RetailMart nightly load';
EXEC dbo.sp_add_job @job_name = N'RetailMart nightly load', @description = N'Runs the five SSIS packages from the catalog';
EXEC dbo.sp_add_jobstep @job_name = N'RetailMart nightly load', @step_name = N'Load the warehouse', @subsystem = N'TSQL',
    @database_name = N'RetailMart', @command = N'EXEC audit.sp_run_ssis_batch';
EXEC dbo.sp_add_jobschedule @job_name = N'RetailMart nightly load', @name = N'Every night at 02:00',
    @freq_type = 4, @freq_interval = 1, @active_start_time = 20000;
EXEC dbo.sp_add_jobserver @job_name = N'RetailMart nightly load';
GO
