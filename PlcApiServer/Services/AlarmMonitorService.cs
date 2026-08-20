// ============================================================================
// AlarmMonitorService.cs
// ============================================================================
// [파일 역할]
//   웹 요청으로 실행되는 API가 아니라, ASP.NET Core의 BackgroundService(호스트 서비스)다.
//   서버가 기동될 때 Program.cs가 builder.Services.AddHostedService<AlarmMonitorService>()로
//   등록해두면, 앱 생명주기 동안 별도의 백그라운드 태스크로 계속 돌면서 알아서 폴링을 반복한다.
//   ※ 현재 Program.cs에서 이 등록 줄이 주석 처리되어 있어 실제로는 동작하지 않는다
//     (활성화하려면 Program.cs의 //builder.Services.AddHostedService<AlarmMonitorService>();
//      주석을 해제하면 된다).
//
// [처리 흐름 — "PLC → 이 서비스 → DB" 방향. 웹 요청이 아니라 타이머가 트리거한다]
//   1) 서버 기동 시 ExecuteAsync가 자동 실행되고, appsettings.json의 "PlcMonitor" 설정
//      (Enabled/IntervalMs/ChunkSize/TreatNonZeroAsOn)을 읽어 폴링 주기를 정한다.
//   2) 매 IntervalMs(기본 1000ms)마다 PollOnceAsync를 반복 실행:
//        a) DB(MariaDB ez_scada)에서 tb_alarm_tag ⨝ tb_plc 조인으로 "감시할 태그 목록"을
//           조회한다 (한 번 조회한 목록은 tagCacheMs 동안 메모리에 캐시해서 매 폴링마다 DB에
//           다시 SELECT하지 않는다).
//        b) 같은 PLC(plcId)별로 묶어서, PlcServiceCache.GetOrCreate(plc)로 PlcService를 얻고
//           ReadWordsAsync로 실제 PLC와 TCP 통신해서 태그 주소들의 현재 값을 읽어온다
//           (Services/PlcService*.cs가 LS/Mitsubishi/Modbus 프로토콜로 변환해 처리).
//        c) 직전 상태(_alarmState 캐시)와 비교해서 ON/OFF가 바뀐 태그만 추려낸다.
//        d) 상태가 바뀐 태그가 있으면, 그때서야 DB 연결을 열어(tb_alarm_history) 알람 발생/해제를
//           기록한다. 즉 "PLC 값을 읽어서 → 변화가 있으면 → DB에 씀"이 이 파일의 핵심 흐름이다.
//           (Program.cs 쪽의 API 흐름과 반대 방향: API는 "웹→DB/PLC", 이 서비스는 "PLC→DB").
//   ※ 이 서비스가 쓰는 DB 커넥션 문자열은 PlcRepository.ConnectionString(=ConnectionStrings:MariaDb)을
//     그대로 재사용한다 — 별도의 커넥션 문자열을 새로 만들지 않는다.
// ============================================================================

using MySqlConnector;
using System.Globalization;
using PlcApiServer.Repositories;
using PlcApiServer.Models;

namespace PlcApiServer.Services;

public class AlarmMonitorService : BackgroundService
{
    private readonly ILogger<AlarmMonitorService> _logger;
    private readonly IConfiguration _config;
    private readonly PlcRepository _repo;         // tb_plc/커넥션 문자열 접근용 (DB 조회는 이 서비스가 직접 SQL로 수행)
    private readonly PlcServiceCache _cache;       // PLC별 PlcService(TCP 연결) 재사용

    // ── 알람 상태 캐시 (tagId → 마지막 ON/OFF) ──────────────────────────────
    // DB는 OFF→ON / ON→OFF 전환시에만 씀
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, bool> _alarmState = new();

    // ── 태그 목록 캐시 ────────────────────────────────────────────────────────
    // 태그 설정은 자주 바뀌지 않으므로 tagCacheMs 마다만 DB 재조회
    private List<AlarmTagRow>? _cachedValidTags;
    private DateTime            _tagsCachedAt = DateTime.MinValue;

    // 서비스 최초 기동 시: 이전 재시작 전 열린 알람을 DB에서 확인해야 함 → 전체 동기화 1회 강제
    private bool _firstPoll = true;

    public AlarmMonitorService(ILogger<AlarmMonitorService> logger, IConfiguration config, PlcRepository repo, PlcServiceCache cache)
    {
        _logger = logger;
        _config = config;
        _repo = repo;
        _cache = cache;
    }

    // BackgroundService의 진입점 — 호스트(서버)가 시작될 때 자동 호출되고,
    // 서버가 내려갈 때(stoppingToken 취소)까지 무한 루프를 돈다. 웹 요청과는 무관하게 자체 실행됨.
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // appsettings.json → "PlcMonitor" 섹션에서 폴링 동작을 제어
        bool enabled          = _config.GetValue("PlcMonitor:Enabled", true);
        int intervalMs        = _config.GetValue("PlcMonitor:IntervalMs", 1000);
        int chunkSize         = _config.GetValue("PlcMonitor:ChunkSize", 100);
        bool treatNonZeroAsOn = _config.GetValue("PlcMonitor:TreatNonZeroAsOn", true);
        int tagCacheMs        = _config.GetValue("PlcMonitor:TagCacheMs", 30000); // 기본 30초

        if (!enabled)
        {
            _logger.LogInformation("AlarmMonitorService disabled by config.");
            return;
        }

        if (chunkSize < 1) chunkSize = 100;
        _logger.LogInformation(
            "AlarmMonitorService started. IntervalMs={Interval}, ChunkSize={ChunkSize}, TagCacheMs={TagCache}",
            intervalMs, chunkSize, tagCacheMs);

        // ── 메인 폴링 루프: intervalMs 간격으로 PollOnceAsync 반복 ──
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PollOnceAsync(treatNonZeroAsOn, chunkSize, tagCacheMs, stoppingToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "AlarmMonitorService poll error");
            }

            try
            {
                await Task.Delay(intervalMs, stoppingToken);
            }
            catch (TaskCanceledException)
            {
                break;   // 서버 종료 시 Delay가 취소되면 루프 탈출
            }
        }
    }

    // 폴링 1회 실행: [1] 태그 목록 확보 → [2] PLC에서 값 읽기 → [3] 전환 감지 → [4] DB 반영, 4단계로 구성
    private async Task PollOnceAsync(bool treatNonZeroAsOn, int chunkSize, int tagCacheMs, CancellationToken ct)
    {
        // ── [1] 태그 목록 캐시 ────────────────────────────────────────────────
        // tagCacheMs 마다만 DB 재조회. 정상 운영시 매 폴링 SELECT 제거
        if (_cachedValidTags == null ||
            (DateTime.UtcNow - _tagsCachedAt).TotalMilliseconds >= tagCacheMs)
        {
            _cachedValidTags = await LoadAndParseTagsAsync(ct);
            _tagsCachedAt    = DateTime.UtcNow;
            _logger.LogDebug("Tag cache refreshed: {Count} tags", _cachedValidTags.Count);
        }

        var validTags = _cachedValidTags;
        if (validTags.Count == 0)
        {
            _logger.LogWarning("AlarmMonitor: no valid tags configured");
            return;
        }
        _logger.LogDebug("AlarmMonitor polling {TagCount} tags", validTags.Count);

        // ── [2] Phase 1: 모든 PLC 병렬 읽기 ─────────────────────────────────
        // 각 PlcService는 독립된 TCP 연결·락을 가지므로 동시 실행 안전
        var allResults = new System.Collections.Concurrent.ConcurrentBag<(int TagId, bool IsOn, int Raw)>();

        await Task.WhenAll(validTags.GroupBy(t => t.Plc.Id).Select(async plcGroup =>
        {
            var plc = plcGroup.First().Plc;
            var svc = _cache.GetOrCreate(plc);   // PlcServiceCache → 이 PLC 전용 PlcService(TCP 연결) 획득

            foreach (var devGroup in plcGroup.GroupBy(t => t.DeviceType))
            {
                string deviceType = devGroup.Key;
                var addrList = devGroup.Select(t => t.AddressValue).Distinct().OrderBy(a => a).ToList();
                var chunks   = BuildChunks(addrList, chunkSize);   // 인접 주소를 묶어서 한 번의 PLC 요청으로 처리

                var valueMap = new Dictionary<int, int>();
                foreach (var (start, count) in chunks)
                {
                    // Start/Move/End 가 신호 폴링 대기 중이면 먼저 처리되도록 양보
                    while (svc.HasPriorityWaiting)
                        await Task.Delay(50);

                    try
                    {
                        // ── 실제 PLC와의 TCP 통신이 일어나는 지점 (LS/Mitsubishi/Modbus 자동 분기) ──
                        ushort[] values = await svc.ReadWordsAsync(start, count, deviceType);
                        for (int i = 0; i < values.Length; i++)
                            valueMap[start + i] = values[i];
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex,
                            "PLC read failed. PlcId={PlcId}, Device={Device}, Start={Start}, Count={Count}",
                            plc.Id, deviceType, start, count);
                    }
                }

                foreach (var tag in devGroup)
                {
                    if (!valueMap.TryGetValue(tag.AddressValue, out var raw)) continue;
                    bool isOn = treatNonZeroAsOn ? raw != 0 : raw == 1;
                    allResults.Add((tag.TagId, isOn, raw));
                }
            }
        }));

        _logger.LogDebug("Phase1 complete: {ReadCount} tag values read", allResults.Count);

        // ── [3] Phase 2: 전환 태그 필터 ──────────────────────────────────────
        // _alarmState 캐시와 비교 → 상태가 바뀐 태그만 수집
        // _firstPoll=true 이면 전부 통과 (서비스 재기동 후 DB 동기화)
        // ※ 이 단계에서는 _alarmState를 아직 업데이트하지 않음
        //   DB 쓰기 성공 후(Phase 3)에 업데이트해야 실패 시 다음 폴링에서 재시도 가능
        var toWrite = new List<(int TagId, bool IsOn, int Raw)>();
        foreach (var (tagId, isOn, raw) in allResults)
        {
            bool prev = _alarmState.GetOrAdd(tagId, _ => false);
            if (!_firstPoll && isOn == prev) continue;   // 변화 없음 → 생략
            toWrite.Add((tagId, isOn, raw));             // _alarmState는 여기서 변경 안 함
            if (_firstPoll)
                _logger.LogDebug(
                    "Alarm sync (startup): tagId={TagId} isOn={IsOn}", tagId, isOn);
            else
                _logger.LogInformation(
                    "Alarm transition: tagId={TagId} {Prev}→{IsOn} raw={Raw}",
                    tagId, prev ? "ON" : "OFF", isOn ? "ON" : "OFF", raw);
        }
        _firstPoll = false;

        if (toWrite.Count == 0) return;  // 전환 없음 → DB 연결 자체를 안 열어도 됨

        // ── [4] Phase 3: DB 전환 적용 → 성공한 태그만 _alarmState 업데이트 ──────
        // DB 쓰기 실패 시 _alarmState를 갱신하지 않으므로
        // 다음 폴링에서 prev != curr 로 감지되어 자동 재시도됨
        // 여기서 열리는 커넥션이 이 파일에서 유일하게 DB(MariaDB)에 실제로 접속하는 지점이다.
        using var conn = new MySqlConnection(_repo.ConnectionString);
        await conn.OpenAsync(ct);
        foreach (var (tagId, isOn, raw) in toWrite)
        {
            await ApplyAlarmTransitionAsync(conn, tagId, isOn, raw, ct);
            _alarmState[tagId] = isOn;   // DB 성공 후에만 캐시 갱신
            _logger.LogDebug("Alarm DB updated: tagId={TagId} isOn={IsOn}", tagId, isOn);
        }
    }

    /// <summary>
    /// DB에서 태그 목록을 읽고 주소 파싱까지 완료한 리스트를 반환한다.
    /// SELECT ... FROM tb_alarm_tag t JOIN tb_plc p → 감시 대상 태그 + 해당 PLC 접속정보를 한 번에 조회.
    /// </summary>
    private async Task<List<AlarmTagRow>> LoadAndParseTagsAsync(CancellationToken ct)
    {
        using var conn = new MySqlConnection(_repo.ConnectionString);
        await conn.OpenAsync(ct);

        var tags = new List<AlarmTagRow>();
        using (var cmd = new MySqlCommand(@"
SELECT t.tag_id, t.address, t.enabled,
       p.plc_id, p.ip, p.port, p.plc_type, p.label, p.enabled AS plc_enabled
  FROM tb_alarm_tag t
  JOIN tb_plc p ON t.plc_id = p.plc_id
 WHERE t.enabled = 1 AND p.enabled = 1", conn))
        using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                tags.Add(new AlarmTagRow
                {
                    TagId   = reader.GetInt32(0),
                    Address = reader.GetString(1),
                    Plc = new PlcConfigRow(
                        reader.GetString(3),
                        reader.GetString(4),
                        reader.GetInt32(5),
                        reader.GetString(6),
                        reader.GetString(7),
                        reader.GetBoolean(8)
                    )
                });
            }
        }

        // DB에서 읽은 address 문자열(예: "M100", "0xC9")을 (디바이스, 숫자주소)로 파싱해서
        // 이후 PlcService.ReadWordsAsync에 바로 넘길 수 있는 형태로 만들어둔다.
        var valid = new List<AlarmTagRow>();
        foreach (var tag in tags)
        {
            var parsed = ParseAddressFull(tag.Address);
            if (parsed == null)
            {
                _logger.LogWarning("Skip tag {TagId} invalid address: {Address}", tag.TagId, tag.Address);
                continue;
            }
            tag.DeviceType   = parsed.Value.Device;
            tag.AddressValue = parsed.Value.Addr;
            valid.Add(tag);
        }
        return valid;
    }

    /// <summary>
    /// 정렬된 주소 목록을 chunkSize 간격 기준으로 청크로 묶는다.
    /// count = 청크 내 실제 필요한 주소 범위(max - min + 1)만 반환.
    /// (인접한 태그 주소를 한 번의 PLC 읽기 요청으로 묶어서 TCP 왕복 횟수를 줄이기 위한 최적화)
    /// </summary>
    private static List<(int Start, int Count)> BuildChunks(List<int> sortedAddrs, int chunkSize)
    {
        var result = new List<(int, int)>();
        if (sortedAddrs.Count == 0) return result;

        int s = sortedAddrs[0];
        int maxInChunk = sortedAddrs[0];

        foreach (var a in sortedAddrs)
        {
            if (a > s + chunkSize - 1)
            {
                int cnt = Math.Min(maxInChunk - s + 1, 65536 - s);
                if (cnt > 0) result.Add((s, cnt));
                s = a;
                maxInChunk = a;
            }
            else
            {
                maxInChunk = a;
            }
        }
        {
            int cnt = Math.Min(maxInChunk - s + 1, 65536 - s);
            if (cnt > 0) result.Add((s, cnt));
        }
        return result;
    }

    /// <summary>
    /// PLC 주소 문자열을 (디바이스 접두어, 숫자 주소) 로 파싱한다.
    ///
    ///   "0xC9"  → ("D", 201)   — 0x 16진수는 D 레지스터로 간주
    ///   "0x82"  → ("D", 130)
    ///   "D201"  → ("D", 201)
    ///   "M7000" → ("M", 7000)
    ///   "X10"   → ("X", 10)
    ///   "80"    → ("D", 80)    — 접두어 없는 숫자는 D로 간주
    ///   "40001" → ("D", 40001) — Modbus 표준 주소는 숫자 그대로 유지
    ///
    /// 주의: 이 디바이스 접두어는 PlcType이 "MITSUBISHI"일 때만 실제로 반영된다.
    ///       LS 타입은 PlcService.Ls.cs가 접두어를 무시하고 항상 D 레지스터로 읽으므로,
    ///       LS PLC에 M/X/Y 등 D가 아닌 주소를 등록하면 의도와 다른 값을 읽어올 수 있다.
    /// </summary>
    private static (string Device, int Addr)? ParseAddressFull(string? address)
    {
        if (string.IsNullOrWhiteSpace(address)) return null;
        address = address.Trim();

        // ── 0x 16진수 표기 ──────────────────────────────────────────
        if (address.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            if (int.TryParse(address.AsSpan(2), NumberStyles.HexNumber, null, out int hex))
                return ("D", hex);
            return null;    // "0x" 뒤에 올바른 hex 없음
        }

        // ── 알파벳 접두어 분리 (D, M, X, Y, W, B, R, S …) ─────────
        int i = 0;
        while (i < address.Length && char.IsLetter(address[i])) i++;

        string device  = i > 0 ? address[..i].ToUpperInvariant() : "D";
        string numPart = address[i..];

        if (int.TryParse(numPart, out int v))
            return (device, v);

        return null;    // 숫자 부분 파싱 실패
    }

    /// <summary>
    /// tb_alarm_history 테이블에 알람 발생/해제를 반영한다 (DB에 실제로 쓰는 부분).
    ///   isOn=true  이고 아직 열린 이력이 없으면 → 새 알람 행 INSERT (occur_time = 지금)
    ///   isOn=false 이고 열린 이력이 있으면      → 그 행에 clear_time = 지금 UPDATE
    /// </summary>
    private static async Task ApplyAlarmTransitionAsync(MySqlConnection conn, int tagId, bool isOn, int rawValue, CancellationToken ct)
    {
        long? openId = null;
        using (var cmdSel = new MySqlCommand(@"
SELECT history_id
  FROM tb_alarm_history
 WHERE tag_id = @tagId AND clear_time IS NULL
 ORDER BY occur_time DESC
 LIMIT 1", conn))
        {
            cmdSel.Parameters.AddWithValue("@tagId", tagId);
            var obj = await cmdSel.ExecuteScalarAsync(ct);
            if (obj != null && obj != DBNull.Value)
                openId = Convert.ToInt64(obj);
        }

        if (isOn)
        {
            if (openId == null)
            {
                using var cmdIns = new MySqlCommand(@"
INSERT INTO tb_alarm_history(tag_id, occur_time, value_at_occur)
VALUES (@tagId, NOW(), @val)", conn);
                cmdIns.Parameters.AddWithValue("@tagId", tagId);
                cmdIns.Parameters.AddWithValue("@val", rawValue.ToString());
                await cmdIns.ExecuteNonQueryAsync(ct);
            }
        }
        else
        {
            if (openId != null)
            {
                using var cmdUpd = new MySqlCommand(@"
UPDATE tb_alarm_history
   SET clear_time = NOW()
 WHERE history_id = @id", conn);
                cmdUpd.Parameters.AddWithValue("@id", openId.Value);
                await cmdUpd.ExecuteNonQueryAsync(ct);
            }
        }
    }
}
