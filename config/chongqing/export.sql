-- 重庆货位地图与设备清单导出（只读，只有 select）。设计见 _Claude辅助\docs\模拟器标准化设计.md 第 6 节。
--
-- 在本目录（config\chongqing）下执行，生成 cells.csv、devices.json：
--   set PGPASSWORD=...（连接串见 SXC_CQ\RCS.Presentation.Rest\appsettings.json 的 Database:Default）
--   set PGOPTIONS=-c default_transaction_read_only=on
--   D:\highgo\database\6.0.4\bin\psql.exe -h 127.0.0.1 -p 5866 -U highgo -d ssrcs_sxccq -f export.sql
--
-- 2026-10-20 本地库实测：cells.csv 1692 行；devices.json 43 台
-- （t_device_main：Conveyor 23、Elevator 2、Laneway 3、SafetyDoor 4、Scanner 2；wcs_device：Vehicle 6、Laneway 3）。

\encoding UTF8
\set ON_ERROR_STOP on

-- 货位地图：6 列 cell,tier,bay,row,code,device
--   code   = 二维码码值（rcs_wcscell.cell_id）；轿厢位置由 project.json 的 sharedCodes 覆盖
--   device = 关联设备号（提升机车位、输送线口）
--   货位类型 -1 是墙，不进地图（用户 2026-10-20 确认：同层同一直线上不存在的货位走不通）
\copy (select w.cell_code as cell, w.f_z as tier, w.f_x as bay, w.f_y as row, r.cell_id as code, nullif(w.cell_code_wms, '') as device from wcs_cell w join rcs_wcscell r on r.cell_code = w.cell_code where coalesce(w.cell_type, 0) <> -1 order by w.f_z, w.f_x, w.f_y) to 'cells.csv' with (format csv, header)

-- 设备清单：t_device_main（输送线、提升机、巷道、扫码器、安全门）+ wcs_device（车）
--   params 原样取 device_params（含 connection、server、readTag、writeTag、unitId）
\pset format unaligned
\pset tuples_only on
\o devices.json
select jsonb_pretty(jsonb_agg(d order by d->>'source', (d->>'id')::int))
from (
    select jsonb_build_object(
               'id', device_id::int,
               'source', 't_device_main',
               'type', device_type,
               'driver', device_driver,
               'params', device_params::jsonb) as d
    from t_device_main
    union all
    select jsonb_build_object(
               'id', deviceno,
               'source', 'wcs_device',
               'type', case when device_kind = 3 then 'Vehicle' else device_type end,   -- 车的 device_type 是 '3'
               'name', device_name,
               'driver', device_driver,
               'disabled', coalesce(devce_disable, 0) <> 0,
               'params', device_params::jsonb)
    from wcs_device
) x;
\o
