"""优化模块目录与选择合同；纯数据，不加载图像、线程、模型或用户文件。"""
from __future__ import annotations

from copy import deepcopy
import hashlib
import json

VERSION = 'optimization-registry-v16'
# 旧版全局设置不参与选择或配置指纹；不修改磁盘上的旧配置。
_RETIRED_ALTITUDE_KEY = 'AA平滑升降'
ICON_TRACKING_KEY = 'AA图标时序识别'
SITE_BINDING_KEY = 'AA固定站点绑定'
REPORT_KEY = 'AA报告发布'
HOLD_KEY = 'AA持键续期'
TURN_KEY = 'AA转身控制'
INTAKE_KEY = 'AA发现领取'
LOCALIZER_KEY = 'AA定位影子'
SCALE_RETRY_KEY = 'AA尺度定位备用'
MASK_KEY = 'AA图标掩膜影子'
RECOVERY_KEY = 'AA跳变隔离影子'
SHELL_KEY = 'AA蛋壳复核影子'
SHELL_TEMPLATE_RELATIVE = 'models/icon-baselines/egg-shell-v1/manifest.json'
SHELL_MANIFEST_MAX_BYTES = 65_536
SHELL_MAX_ASSETS = 16
SHELL_MAX_ASSET_BYTES = 8_000_000
SHELL_MAX_TOTAL_BYTES = 8_000_000


def _variant(value, label, version, *, status='candidate', expected=0, measured=None,
             benefit='', cost='', evidence='', scope='', available=True):
    return dict(value=value, label=label, version=version, status=status, available=available,
                runtime_available=available, unavailable_reason='',
                expected_score=expected, measured_score=measured, benefit=benefit, cost=cost,
                evidence=evidence, measurement_scope=scope)


def _legacy(version):
    return _variant('legacy', 'A基线', version, status='baseline',
                    benefit='保留原实现，作为单模块对照', cost='保留该模块原有限制', scope='对照基准，0不代表无缺陷')


def _off():
    return _variant('off', '关闭', 'off-v1', status='baseline', benefit='不运行额外计算', cost='不生成影子比较')


# 输入轨专用合同：由轨型及已验来源选择，不向 AA 或编辑器增加配置项。
# 回退应停用本条输入轨，而非退回已证实不等价的坐标格或无证据补键。
RECORDED_REPLAY = _variant('input_track_v1', '原始输入轨', 'recorded-bounded-late-drain-v35',
    expected=2, measured=None, benefit='原定松键优先，少量迟到位移保序排空；短视觉波动有独立复核窗',
    cost='符合条件的小位移可在原纯松键后提交，保持其相互顺序，不延长持键或追发未知回执',
    evidence='tests/test_recorded_tolerance_v35.py；tests/test_recorded_mouse_batch_native.py；tests/test_recorded_release_v34.py',
    scope='内存复现历史晚唤醒及混合键鼠调用；不代表游戏收包或完整实机通过')


RECORDED_FEEDBACK = _variant('derived_feedback', '编辑后跟线', 'recorded-feedback-v1',
    expected=1, measured=None, benefit='删点与拖点同步改变执行几何，所选直线沿进度完成空中净升降，原轨只读',
    cost='编辑后整条使用视觉反馈及相机转向；输入秒数是高度代理，不是实测海拔；无地形净空预测',
    evidence='tests/test_route_workbench_execution.py；tests/test_recorded_feedback_runtime.py',
    scope='用户显式几何编辑才选择此变体；原始录制保持v29宏；纯Mock接线验证，实机待验')


MODULES = (
    dict(id='report', key=REPORT_KEY, label='报告发布', default='async', mode='live',
         reason='避免文件读取、覆盖计算和报告写入占用控制线程。',
         variants=[_legacy('sync-publish-v1'), _variant('async', '异步发布', 'aa-report-writer-v2',
             expected=2, measured=2, benefit='控制线程不等写盘，保留覆盖尾段与关闭屏障',
             cost='后台队列和快照复制；关闭失败必须保留资源',
             evidence='历史测量已归档；适用范围见本项说明，不代表当前实机验收', scope='ce4运行publish最大约3.45ms；仅发布阶段，整线仍失败')],
         history=[dict(version='aa-report-writer-v2', outcome='发布阻塞明显下降；未解决全部心跳超时')]),
    dict(id='hold', key=HOLD_KEY, label='持键续期时序', default='before_yaw', mode='live',
         reason='慢转镜头调用可能让原本新鲜的续期证据过期。',
         variants=[_legacy('yaw-before-hold-v1'), _variant('before_yaw', '已有W先续期', 'aa-renew-before-yaw-v1',
             expected=1, benefit='当前决策继续持W时，先用新鲜证据续期再转镜头',
             cost='改变输入时序；旧帧按实际心跳软释放，可能增加短停',
             evidence='历史测量已归档；适用范围见本项说明，不代表当前实机验收', scope='定向反例通过，尚无完整实机收益评分')], history=[]),
    dict(id='turn', key=TURN_KEY, label='转身控制', default='continuous', mode='live',
         reason='原短W/S可能拉回角色朝向；预测对齐不能替代真实箭头。',
         variants=[_legacy('brain-pivot-ws-v1'), _variant('continuous', '有界连续转身', 'aa-continuous-align-v1',
             expected=1, benefit='避免循环S打断跟随，保留原箭头/SIFT校正资格',
             cost='连续转身会产生位移，受6秒/25米限制；实机仍待验',
             evidence='历史测量已归档；适用范围见本项说明，不代表当前实机验收', scope='有限模拟；不能推断实际转弯通过')],
         history=[dict(version='recorded-shape-corridor-v2', outcome='仅录制航线：按安全的前方航段转弯，用连续原生定位确认越过形状点。104 的 w223/w230 两处短弯在定位与朝向可用的闭环 Mock 中均未刹车；尚非实机复飞成绩。'),
                  dict(version='recorded-path-v1', outcome='仅明确录制＋连续转身：原生定位测速、小弯前视及相邻平滑动作交接。104的57个独立动作段模拟，0.8/1/1.2倍速松W 54→52/54→53/54→54；有界逐帧几何检查有额外成本，w26仍停车；非整线实机评分', expected_score=1, measured_score=1),
                  dict(version='aa-raw-gate-v1', outcome='负收益：9bbe起步偏移后停止；仅历史，不作为可用变体')]),
    dict(id='intake', key=INTAKE_KEY, label='模型结果领取', default='timely', mode='live',
         reason='模型完成后不应等待下一次旧识别入口才能领取。',
         variants=[_legacy('egg-trial-session-v1'), _variant('timely', '及时领取', 'aa-result-owner-v1',
             expected=2, measured=1, benefit='独立owner领取完成结果，保原源帧/取消规则',
             cost='额外owner与暂停/刷盘协调成本；现有识别模式不适用',
             evidence='历史测量已归档；适用范围见本项说明，不代表当前实机验收', scope='45ms受控假推理领取296→31ms；不是实机模型性能')], history=[]),
    dict(id='icon_tracking', key=ICON_TRACKING_KEY, label='特殊奇波／蛋连续识别', default='multitracked', mode='live',
         reason='两类图标共用来源严格的连续跟踪，保留清晰类别证据并处理金光期间的当前帧观测。',
         variants=[_legacy('journal-single-frame-v1'),
             _variant('tracked', '清晰证据＋连续跟踪', 'shared-icon-lk-v2', expected=2, measured=1,
             benefit='蛋原节拍12帧中单帧5次→确认7次，真实Journal仍同蛋一条小地图记录',
             cost='首帧待确认；强光仍可能无图像支持，新增平均约2ms；本批仅AA＋现有识别',
             evidence='历史测量已归档；适用范围见本项说明，不代表当前实机验收', scope='单遭遇观察覆盖局部收益，非独立召回/精度；特殊奇波连续实机素材不足'),
             _variant('multitracked', '多目标连续识别', 'shared-icon-multi-v1', expected=2, measured=1,
             benefit='受控16px近邻双蛋和同站三目标可分轨，蛋/特殊轨迹身份进入实际记录与目录配对',
             cost='重叠或关联不唯一仍未知；6px关联窗可能增加高速重获失败，本批仅AA＋现有识别',
             evidence='历史测量已归档；适用范围见本项说明，不代表当前实机验收', scope='受控多目标+原单蛋序列仍7观察，非真实双蛋召回/精度保证')],
         history=[dict(version='shared-icon-lk-v1', outcome='单LK反复丢清晰种子，12帧仅1次确认，负收益不交付'),
                  dict(version='shared-icon-lk-v2', outcome='短期身份重获＋双向局部匹配，真实蛋链5→7观察，待实机')]),
    dict(id='site_binding', key=SITE_BINDING_KEY, label='发现固定站点绑定', default='catalog_site', mode='live',
         reason='识别与坐标来源分开；可靠唯一关联后用固定目录坐标显示并按站点去重。',
         variants=[_legacy('journal-projected-position-v1'),
             _variant('catalog', '唯一站点关联', 'fixed-site-binding-v1', expected=2,
             benefit='特殊奇波与蛋共用固定点关联，保留原始观测并明确目录位置来源',
             cost='需要同帧原定位与两个不同源帧的唯一候选；贴边/无定位/竞争站点不强绑',
             evidence='历史测量已归档；适用范围见本项说明，不代表当前实机验收', scope='目录坐标为关联推测，非新的绝对定位测量；实机正确率待验'),
             _variant('catalog_site', '巢穴跨短轨迹关联', 'fixed-site-egg-pool-v2', expected=2, measured=1,
             benefit='先配原始定位帧再识别；首帧只供证据，存储与Viewer复用严格双源类别确认，不重复要求两次落库',
             cost='识别依赖合格SIFT源帧，有限3帧引用和0.6秒准入；特殊不跨轨合票，歧义不强绑',
             evidence='历史测量已归档；适用范围见本项说明，不代表当前实机验收', scope='v7实机已5次关联；单次落库被重复确认门隐藏已修，定向持久化/Viewer通过，下一轮实机待验')],
         history=[dict(version='fixed-site-binding-v1', outcome='202实测绑定未开启；即使开启，短轨隔离仍可能让每轨只得一张内区定位证据'),
                  dict(version='fixed-site-egg-pool-v1', outcome='2e6e两次pending曾失败；15b822后续202成功绑定300036且用户确认落图，不能把该成功归作v2调度实机验证'),
                  dict(version='fixed-site-egg-pool-v2', outcome='最新2d967实机5次绑定，但单次落库又被单帧门排除；registry v8补严格双源确认复用，不虚增观测次数，待新实机')]),
    dict(id='scale_retry', key=SCALE_RETRY_KEY, label='尺度定位备用', default='off', mode='live',
         reason='原定位拒绝后，使用此前原接受帧的短期尺度档案复核，不扩大盲飞。',
         variants=[_off(), _variant('guarded', '有界尺度备用', 'sift-profile-fixed-retry-v1',
             expected=1, measured=1, benefit='同run预热40帧后，28帧探索对照13→20个几何接受，原53接受不变',
             cost='仅实验显式启用；须积累尺度档案；7次备用P95约21.18ms，纯水/掩膜不足仍拒绝',
             evidence='out/water-scale-cached-quiet-20261117/result.json；探索窗口，不是独立世界位置真值',
             scope='单CPU离线同68帧；新增7候选、非7次正确定位或实机收益；默认关闭')], history=[]),
    dict(id='localization_shadow', key=LOCALIZER_KEY, label='定位复核影子', default='off', mode='shadow',
         reason='同帧比较定位候选，只记录结果，不更新导航位置。',
         variants=[_off(), _variant('layered', '整环梯度复核', 'aa-layered-v1', expected=0, measured=-2,
             status='negative', benefit='有界局部复核与有限粗到细建议', cost='23张实录ROI全拒且耗时增加，不建议启用',
             evidence='历史测量已归档；适用范围见本项说明，不代表当前实机验收', scope='23张有损ROI、无绝对真值；覆盖/成本负收益'),
             _variant('patch', '固定分区复核', 'aa-patch-consensus-v1', expected=0, measured=-2,
             status='negative', benefit='固定4区一致性复核，不按分数挑区域', cost='23张实录ROI全拒，不建议启用',
             evidence='历史测量已归档；适用范围见本项说明，不代表当前实机验收', scope='6冲突/17不足，未证明精度'),
             _variant('feature_cache', '同候选集合特征缓存', 'aa-feature-cache-v1', expected=1, measured=-1,
             status='negative', benefit='21帧候选数组字节与全部非计时Fix字段等价，复用相同有序瓦片阵列',
             cost='本批17命中/4重建仍无净收益：整理均值0.243→0.468ms，额外峰值约2.20MiB；不建议启用',
             evidence='历史测量已归档；适用范围见本项说明，不代表当前实机验收', scope='单轮21张有损ROI、同窗开/关；整次定位平均+0.28ms有计时噪声，不代表实机或精度')],
         history=[dict(version='aa-feature-cache-v1', outcome='预期减少重复拷贝，21帧对照未见净收益，保留影子选择且默认off；不晋升导航')]),
    dict(id='icon_mask_shadow', key=MASK_KEY, label='结构图标掩膜影子', default='off', mode='shadow',
         reason='减少粗颜色掩膜误删地形；影子SIFT不影响控制。',
         variants=[_off(), _variant('structural', '结构掩膜SIFT', 'aa-structural-sift-v1', expected=1, measured=0,
             benefit='按蛋壳、兔头、部分Boss结构局部排除，未知地形保留',
             cost='23帧位置与原SIFT相同，p50约8.49→11.05ms；帐篷/栖息地未验',
             evidence='历史测量已归档；适用范围见本项说明，不代表当前实机验收', scope='覆盖相同、有额外计算；精度未知')], history=[]),
    dict(id='recovery_shadow', key=RECOVERY_KEY, label='跳变隔离影子', default='off', mode='shadow',
         reason='识别连续重复假峰可能绕过原滤波门的情况，不改滤波器。',
         variants=[_off(), _variant('quarantine', '同源跳变隔离', 'aa-prior-recovery-v1', expected=1, measured=1,
             benefit='重复远峰不凑次数重置，保原锚时刻与有限搜索', cost='可能误拒真实位移；无独立原始锚时仅记录缺锚，不使用TP缓存或融合位姿顶替',
             evidence='历史测量已归档；适用范围见本项说明，不代表当前实机验收', scope='受控反例有效，真实恢复/误拒未知')], history=[]),
    dict(id='shell_shadow', key=SHELL_KEY, label='蛋白壳局部复核影子', default='off', mode='shadow',
         reason='已有候选时只复核局部白壳与金纹，不扫描整张图。',
         variants=[_off(), _variant('local', '局部白壳复核', 'icon-local-verify-v1', expected=1, measured=1,
             benefit='6帧中5帧有候选同中心，含提案p50约6.28ms，对比整图49.84ms',
             cost='无候选仍未知；需显式本地安装（--kind shell），模板与样本同遭遇，不能宣称召回/精度提升',
             evidence='历史测量已归档；适用范围见本项说明，不代表当前实机验收',
             scope='单遭遇CPU计算收益；隔离安装/真实worker已贯通，非独立精度'),
             _variant('local_same_frame', '冷加载后同帧复核', 'icon-local-cold-frame-v1', expected=1, measured=1,
             benefit='固定5帧真实worker对照保住首帧清晰观察：原local只加载，新变体首帧完成candidate复核',
             cost='首次任务加载加复核约22.67ms；原150ms协作预算/鲜度/取消门不变，3张发光帧仍无中心',
             evidence='历史测量已归档；适用范围见本项说明，不代表当前实机验收', scope='单遭遇同5帧首帧消费收益；非召回/精度，不改变提案阈值或确认')],
         history=[dict(version='icon-local-verify-v1', outcome='补齐显式白壳安装；5帧真实worker含1冷加载/3无中心/1候选，默认off与+1成本范围不变')]),
)

DEFAULTS = {item['key']: item['default'] for item in MODULES}
KEYS = frozenset(DEFAULTS)
BY_ID = {item['id']: item for item in MODULES}
BY_KEY = {item['key']: item for item in MODULES}


def validate_value(key, value):
    item = BY_KEY.get(key)
    if item is None:
        raise ValueError('未知实验模块')
    if type(value) is not str or value not in {v['value'] for v in item['variants'] if v['available']}:
        raise ValueError(f'{item["label"]}选项无效或尚未实现')
    return value


def selection(config):
    return {item['id']: validate_value(item['key'], config.get(item['key'], item['default'])) for item in MODULES}


def config_metadata():
    return ({item['key']: item['reason'] + ' 停止后修改，下次运行生效。' for item in MODULES},
            {item['key']: dict(type='drop_down', options=[v['value'] for v in item['variants'] if v['available']],
                option_labels={v['value']: v['label'] for v in item['variants']}) for item in MODULES})


def catalog():
    modules = deepcopy(MODULES)
    for item in modules:
        item['reference_ids'] = []
    return dict(version=VERSION, score_scale=dict(min=-2, max=2,
        description='工程估计：-2明显负收益、-1可能负收益、0未见净收益/基准、+1局部收益、+2较大收益；实测null为未测'),
        modules=modules, references=[], reference_scope='')


def snapshot(config, *, scheme_id, perception_mode='existing'):
    selected = selection(config)
    rows = []
    for item in MODULES:
        value = selected[item['id']]
        variant = next(v for v in item['variants'] if v['value'] == value)
        applicable = (scheme_id == 'autopilot_aa'
                      and not (item['id'] == 'intake' and perception_mode == 'existing'))
        rows.append(dict(module_id=item['id'], requested=value, effective=value if applicable else 'not_applicable',
                         version=variant['version'], mode=item['mode']))
    effective_config = {k: v for k, v in config.items() if k != _RETIRED_ALTITUDE_KEY}
    encoded = json.dumps(effective_config, ensure_ascii=False, sort_keys=True, separators=(',', ':'), allow_nan=False)
    return dict(registry_version=VERSION, config_fingerprint=hashlib.sha256(encoded.encode('utf-8')).hexdigest(),
                modules=rows)
