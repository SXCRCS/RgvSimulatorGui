using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Kean.Tools.RgvSimulatorGui.World
{
    /// <summary>
    /// 码值定位的地图（智世车用）：码值 ⇄ 货位，按方向走一格。
    /// 同一码值可能对应多格（轿厢多层共用一张码）：反查时按车的实际层取。
    /// </summary>
    internal interface ICodeMap
    {
        /// <summary>码值所在的层（1 起）；共用码优先取 preferTier</summary>
        bool TryLocate(int code, int preferTier, out int tier);

        /// <summary>在 tier 层沿 direction（1 X+、2 X-、3 Y-、4 Y+）走一格；走不通返回 false</summary>
        bool TryStep(int code, int tier, int direction, out int next);

        /// <summary>货位编码「层-列-行」；不在图上返回 "?"</summary>
        string CellText(int code, int tier);

        /// <summary>同列同排换到另一层的码值（车随提升机换层用）</summary>
        bool TryShift(int code, int fromTier, int toTier, out int toCode);
    }

    /// <summary>层列排定位的地图（世仓车用）</summary>
    internal interface IGridMap
    {
        bool Contains(int tier, int bay, int row);
    }

    /// <summary>货位地图的一格（cells.csv 一行）；Code 已按 sharedCodes 换成共用码</summary>
    internal sealed record Cell(string Name, int Tier, int Bay, int Row, int Code, int? Device, int Line);

    /// <summary>
    /// 货位地图（cells.csv：cell,tier,bay,row,code,device），设计文档第 6 节。
    /// 码值型车用 code，层列排型车用 tier/bay/row，两者落在同一张表上。
    /// 走一格 = 同层、同一直线上的相邻货位；相邻货位不存在就走不通（不跳过空位）。
    /// X 向 = 列（bay）±1，Y 向 = 排（row）±1。
    /// </summary>
    internal sealed class CellMap : ICodeMap, IGridMap
    {
        public const string Header = "cell,tier,bay,row,code,device";

        private readonly Dictionary<(int Tier, int Bay, int Row), Cell> _grid = new();
        private readonly Dictionary<int, List<Cell>> _byCode = new();
        private readonly Dictionary<string, Cell> _byName = new(StringComparer.OrdinalIgnoreCase);

        public IReadOnlyList<Cell> Cells { get; }

        /// <summary>图上出现过的层（升序）</summary>
        public IReadOnlyList<int> Tiers { get; }

        private CellMap(List<Cell> cells)
        {
            Cells = cells;
            foreach (var cell in cells)
            {
                _grid.TryAdd((cell.Tier, cell.Bay, cell.Row), cell);
                _byName.TryAdd(cell.Name, cell);
                if (!_byCode.TryGetValue(cell.Code, out var list))
                {
                    _byCode[cell.Code] = list = new List<Cell>();
                }
                list.Add(cell);
            }
            Tiers = cells.Select(c => c.Tier).Distinct().OrderBy(t => t).ToList();
        }

        /// <summary>
        /// 导入 cells.csv 并校验：格式、编码重复、坐标重复、非共用码重复、提升机车位缺层。
        /// 错误追加到 errors（指出第几行），有错误时调用方应拒绝启动；返回的地图照样可用于排查。
        /// </summary>
        /// <param name="sharedCodes">提升机号 → 轿厢共用码；值为 null 时沿用库里各层的码值</param>
        /// <param name="hoists">提升机设备号（devices.json 里 type=Elevator 的），用来查车位缺层</param>
        public static CellMap Load(string path, IReadOnlyDictionary<int, int?> sharedCodes, IEnumerable<int> hoists, List<string> errors)
        {
            string file = Path.GetFileName(path);
            var cells = new List<Cell>();
            string[] lines;
            try
            {
                lines = File.ReadAllLines(path);
            }
            catch (Exception ex)
            {
                errors.Add($"{file} 读不了：{ex.Message}");
                return new CellMap(cells);
            }
            if (lines.Length == 0 || !string.Equals(lines[0].Trim().TrimStart('﻿'), Header, StringComparison.OrdinalIgnoreCase))
            {
                errors.Add($"{file} 第 1 行：表头应为 {Header}");
                return new CellMap(cells);
            }
            sharedCodes ??= new Dictionary<int, int?>();
            for (int i = 1; i < lines.Length; i++)
            {
                int line = i + 1;
                if (string.IsNullOrWhiteSpace(lines[i]))
                {
                    continue;
                }
                var parts = lines[i].Split(',');
                if (parts.Length != 6)
                {
                    errors.Add($"{file} 第 {line} 行：应为 6 列，实际 {parts.Length} 列");
                    continue;
                }
                string name = parts[0].Trim();
                if (name.Length == 0
                    || !int.TryParse(parts[1], out int tier) || !int.TryParse(parts[2], out int bay)
                    || !int.TryParse(parts[3], out int row) || !int.TryParse(parts[4], out int code))
                {
                    errors.Add($"{file} 第 {line} 行：cell 为空或 tier/bay/row/code 不是整数");
                    continue;
                }
                int? device = null;
                if (parts[5].Trim().Length > 0)
                {
                    if (!int.TryParse(parts[5], out int d))
                    {
                        errors.Add($"{file} 第 {line} 行：device 不是整数");
                        continue;
                    }
                    device = d;
                }
                // yzc 轿厢位置：sharedCodes 指定了共用码的提升机，各层车位的码值统一换成共用码
                if (device is int hoist && sharedCodes.TryGetValue(hoist, out int? shared) && shared is int sharedCode)
                {
                    code = sharedCode;
                }
                cells.Add(new Cell(name, tier, bay, row, code, device, line));
            }

            foreach (var group in cells.GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            {
                errors.Add($"{file} 编码重复：{group.Key}（第 {string.Join("、", group.Select(c => c.Line))} 行）");
            }
            foreach (var group in cells.GroupBy(c => (c.Tier, c.Bay, c.Row)).Where(g => g.Count() > 1))
            {
                errors.Add($"{file} 层列排重复：{group.Key.Tier}-{group.Key.Bay}-{group.Key.Row}（第 {string.Join("、", group.Select(c => c.Line))} 行）");
            }
            foreach (var group in cells.GroupBy(c => c.Code).Where(g => g.Count() > 1))
            {
                // yzc 码值只允许同一台提升机的共用码在各层重复，其余重复都是错
                bool sharedOk = group.All(c => c.Device is int h && group.First().Device == h
                    && sharedCodes.TryGetValue(h, out int? s) && s == group.Key);
                if (!sharedOk)
                {
                    errors.Add($"{file} 非共用码重复：码值 {group.Key} 出现在 {string.Join("、", group.Select(c => $"{c.Name}（第 {c.Line} 行）"))}");
                }
            }

            var map = new CellMap(cells);
            foreach (int hoist in (hoists ?? Enumerable.Empty<int>()).Concat(sharedCodes.Keys).Distinct())
            {
                var slots = cells.Where(c => c.Device == hoist).ToList();
                if (slots.Count == 0)
                {
                    errors.Add($"{file} 提升机 {hoist} 在图上没有车位（device 列没有 {hoist}）");
                    continue;
                }
                // yzc 提升机车位缺层：图上每一层都要有这台提升机的车位，且每层只能一个
                var missing = map.Tiers.Except(slots.Select(c => c.Tier)).ToList();
                if (missing.Count > 0)
                {
                    errors.Add($"{file} 提升机 {hoist} 车位缺层：缺第 {string.Join("、", missing)} 层");
                }
                foreach (var dup in slots.GroupBy(c => c.Tier).Where(g => g.Count() > 1))
                {
                    errors.Add($"{file} 提升机 {hoist} 第 {dup.Key} 层有多个车位：{string.Join("、", dup.Select(c => c.Name))}");
                }
            }
            return map;
        }

        public bool TryGetCell(string name, out Cell cell) => _byName.TryGetValue(name ?? "", out cell);

        public bool TryGetCell(int tier, int bay, int row, out Cell cell) => _grid.TryGetValue((tier, bay, row), out cell);

        /// <summary>码值所在格；共用码优先取 preferTier 层的那一格</summary>
        public bool TryGetCell(int code, int preferTier, out Cell cell)
        {
            cell = null;
            if (!_byCode.TryGetValue(code, out var list))
            {
                return false;
            }
            cell = list.FirstOrDefault(c => c.Tier == preferTier) ?? list[0];
            return true;
        }

        public bool Contains(int tier, int bay, int row) => _grid.ContainsKey((tier, bay, row));

        public bool TryLocate(int code, int preferTier, out int tier)
        {
            tier = TryGetCell(code, preferTier, out var cell) ? cell.Tier : 0;
            return cell != null;
        }

        public bool TryStep(int code, int tier, int direction, out int next)
        {
            next = code;
            // yzc 只在实际层上找起点：码值不在这一层就走不通
            if (!_byCode.TryGetValue(code, out var list) || list.FirstOrDefault(c => c.Tier == tier) is not Cell from)
            {
                return false;
            }
            var (bay, row) = direction switch
            {
                1 => (from.Bay + 1, from.Row),   // X+
                2 => (from.Bay - 1, from.Row),   // X-
                3 => (from.Bay, from.Row - 1),   // Y-
                4 => (from.Bay, from.Row + 1),   // Y+
                _ => (0, 0)
            };
            // yzc 相邻货位不存在就走不通，不跳过空位（用户 2026-10-20 确认；货位类型 -1 是墙，导出时已排除）
            if (!_grid.TryGetValue((tier, bay, row), out var to))
            {
                return false;
            }
            next = to.Code;
            return true;
        }

        public string CellText(int code, int tier) => TryGetCell(code, tier, out var cell) ? cell.Name : "?";

        public bool TryShift(int code, int fromTier, int toTier, out int toCode)
        {
            toCode = code;
            if (!TryGetCell(code, fromTier, out var from) || !_grid.TryGetValue((toTier, from.Bay, from.Row), out var to))
            {
                return false;
            }
            toCode = to.Code;
            return true;
        }
    }
}
