# C# 巡航核心 Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 从版本化新格式载入普通航线，用已验证的位置帧驱动可离线验证的巡航状态。

**Architecture:** 航线校验和 JSON 读取独立于巡航会话。会话由单个运行循环持有，位置采集和 HTTP 由外部模块接入。

**Tech Stack:** .NET 10，System.Text.Json，xUnit。

**Spec:** [C# 迁移设计](../specs/2026-12-08-csharp-migration-design.md)

## 约束

工作在本地 `csharp`。使用新版文件格式和合成位姿。生产核心只引用 .NET 标准库。测试无需启动游戏或访问用户数据。

## 实施

- [x] 在 `dotnet/Apap.Patrol.Tests` 添加航线加载与巡航状态测试，先运行 `dotnet test dotnet/Apap.Patrol.Tests`，确认缺少实现时失败。
- [x] 在 `dotnet/Apap.Patrol/RoutePlan.cs` 定义和校验不可变航线，在 `RouteJson.cs` 解析 `apap.route` v1。测试覆盖版本、未知字段、缺字段、重复 ID、非法半径和只读集合。
- [x] 在 `dotnet/Apap.Patrol/PatrolSession.cs` 实现生命周期、最新位置帧顺序、米到地图单位的到点校验。测试覆盖暂停、恢复、停止、单帧单航点、重复帧和末点完成。
- [x] 在 Debug 和 Release 下运行 18 项离线测试并检查差异。第一轮因缺少巡航实现而失败，加入实现后两种配置均通过。

独立复核确认，当前会话只能识别已经交付过的帧。恢复或重连之前采集、之后才到达的帧由未来位置适配器基于采集边界丢弃，详见设计中的后续衔接。
