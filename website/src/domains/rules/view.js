import { esc } from "../../core/dom.js";
import { ASCENT_MULTIPLIERS, biomeInfo, formatInfo, playstyleInfo, TIERS } from "../../core/game.js";
import { gradePill } from "../../core/grade.js";

export function rulesPage() {
  const formatRows = [0, 1, 2].map((key) => {
    const info = formatInfo(key);
    const mult = key === 0 ? "1.00x（菜鸟新人 0.75x）" : key === 1 ? "随天阶 1.06x ~ 1.75x" : "按路线倍率再乘天阶倍率";
    return `<tr><td><strong>${esc(info.full)}</strong></td><td>${esc(info.note)}</td><td class="mono">${mult}</td></tr>`;
  }).join("");

  const multRows = [{ value: -1, mult: 0.75 }, ...ASCENT_MULTIPLIERS.map((mult, index) => ({ value: index, mult }))]
    .map((row) => `<tr><td>${gradePill(row.value, { compact: true })}</td><td class="mono">${row.mult.toFixed(2)}x</td></tr>`).join("");

  const tierRows = TIERS.map((tier) => `<tr>
    <td><strong style="color:${tier.hex}">${esc(tier.name)}</strong></td>
    <td class="mono">${esc(tier.range)}</td>
    <td>${esc(tier.div)}</td>
  </tr>`).join("");

  const biomeChips = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10].map((index) => {
    const info = biomeInfo(index);
    return `<span class="biome-chip" style="--biome:${info.hex}"><i></i>${esc(info.name)}</span>`;
  }).join("");

  return `<div class="page-masthead enter"><div><div class="eyebrow">PCSR HANDBOOK</div><h1>赛制与规则</h1>
    <p>与游戏内《PCSR 手册》同源的口径说明：赛制倍率、玩法维度、零和 ELO、进度补偿、段位体系与 PB / BPT 台账。</p></div></div>

  <section class="rules-sheet notice-sheet enter" aria-labelledby="rules-format">
    <div class="sheet-head"><div class="section-heading section-compact"><div><div class="eyebrow">FORMATS</div><h2 id="rules-format">三大核心赛制与玩法维度</h2>
      <p>赛制、天阶与玩法互相正交，并编入房间魔数实现匹配池隔离；ELO 倍率在全部倍率之后统一乘算。</p></div></div></div>
    <div class="perforation" aria-hidden="true"></div>
    <div class="rules-body">
      <div class="table-wrap"><table class="rules-table">
        <thead><tr><th>赛制</th><th>说明</th><th>模式基础系数</th></tr></thead>
        <tbody>${formatRows}</tbody>
      </table></div>
      <div class="rule-notes">
        <h3>玩法维度：纯体术（PureBody）</h3>
        <ul>
          <li>${esc(playstyleInfo(0).name)}：${esc(playstyleInfo(0).note)}。</li>
          <li>${esc(playstyleInfo(1).name)}：${esc(playstyleInfo(1).note)}，可与任意赛制 / 天阶组合。</li>
          <li>标准与纯体术使用独立的匹配池与 PB 台账，两者不会互相匹配。</li>
        </ul>
      </div>
    </div>
  </section>

  <section class="rules-sheet notice-sheet enter" aria-labelledby="rules-elo">
    <div class="sheet-head"><div class="section-heading section-compact"><div><div class="eyebrow">RATING</div><h2 id="rules-elo">零和 ELO、进度补偿与段位</h2>
      <p>每场对局由云端权威结算，客户端本地预估仅作即时展示，最终以云端权威分为准。</p></div></div></div>
    <div class="perforation" aria-hidden="true"></div>
    <div class="rules-body rules-two-col">
      <div>
        <h3>评分要点</h3>
        <ul class="rule-list">
          <li><strong>零和结算</strong>：胜者加分与败者扣分对称，K 值定级期 50、常规 40、高分（1650+）32。</li>
          <li><strong>天阶倍率</strong>：难度越高倍率越高，影响基础分权重。</li>
          <li><strong>单群系冲刺天阶映射</strong>：天阶 4 按天阶 3 倍率（1.18x）、天阶 8 按天阶 7 倍率（1.60x）计算，其他赛制不受影响。</li>
          <li><strong>进度补偿</strong>：胜者领先幅度越大奖励越高；败者爬得越多扣得越少（高分 1650+ 取消完成度减免）。</li>
          <li><strong>获胜保底</strong>：胜者存在最低加分明细，不随赛制倍率缩放。</li>
          <li><strong>防刷分</strong>：分差超过 650 权重减半；以本局开赛时刻往前 20 分钟内已结算对局计，第 3 局权重减半、第 4 局起记 0 ELO。</li>
          <li><strong>定级赛</strong>：前 10 场为定级期，初始种子分由原版 RANKED 软折算（850 ~ 1500）。</li>
          <li><strong>作废局</strong>：双方均不加分、不计胜负，例如双方几乎同时登顶（差 ≤ 16ms）或连接中断。</li>
        </ul>
      </div>
      <div>
        <h3>天阶难度倍率</h3>
        <div class="table-wrap"><table class="rules-table compact">
          <thead><tr><th>天阶</th><th>倍率</th></tr></thead>
          <tbody>${multRows}</tbody>
        </table></div>
      </div>
    </div>
    <div class="perforation" aria-hidden="true"></div>
    <div class="rules-body">
      <h3>段位体系</h3>
      <div class="table-wrap"><table class="rules-table">
        <thead><tr><th>段位</th><th>ELO 区间</th><th>小段位划分</th></tr></thead>
        <tbody>${tierRows}</tbody>
      </table></div>
    </div>
  </section>

  <section class="rules-sheet notice-sheet enter" aria-labelledby="rules-pb">
    <div class="sheet-head"><div class="section-heading section-compact"><div><div class="eyebrow">PERSONAL BESTS</div><h2 id="rules-pb">PB 台账、BPT 与赛段</h2>
      <p>全维度 PB 台账跨设备、跨版本稳定保存，并随战报自动同步到云端。</p></div></div></div>
    <div class="perforation" aria-hidden="true"></div>
    <div class="rules-body">
      <ul class="rule-list">
        <li><strong>全山标准 PB</strong>：全山标准局的最快完赛用时，并记录平均用时与完赛次数。</li>
        <li><strong>平均速通榜门槛</strong>：全服速通榜的平均视图（含群系榜首概览）需至少 <strong>10</strong> 次有效样本才可上榜；最佳视图与 BPT 不受此限制。</li>
        <li><strong>天阶 PB</strong>：天阶 7 与天阶 8 的全山登顶用时。</li>
        <li><strong>单群系冲刺 PB</strong>：10 个可采集群系各自的冲刺最快用时。</li>
        <li><strong>赛段 PB</strong>：每个群系赛段的单段用时，用于 BPT 推算与战后战报对比。</li>
        <li><strong>BPT（最佳可能时间）</strong>：四层互斥路线逐层取最优候选之和——海岸 → 雨林/森蕈 → 雪山/方山 →（火山+熔炉）或（雾沼+城塞）；任一层缺赛段记录则不可计算。</li>
        <li><strong>玩法隔离</strong>：标准玩法与纯体术的 PB 台账完全独立。</li>
      </ul>
      <h3>群系一览</h3>
      <div class="biome-grid">${biomeChips}</div>
    </div>
  </section>

  <section class="rules-sheet notice-sheet enter" aria-labelledby="rules-fair">
    <div class="sheet-head"><div class="section-heading section-compact"><div><div class="eyebrow">FAIR PLAY</div><h2 id="rules-fair">公平竞赛与 PCSR 昵称</h2>
      <p>PCSR 以实时同屏博弈与严密校验为核心，为速通天梯提供可信的竞技环境。</p></div></div></div>
    <div class="perforation" aria-hidden="true"></div>
    <div class="rules-body rules-two-col">
      <div>
        <h3>对局与反作弊</h3>
        <ul class="rule-list">
          <li>排位局禁止复活，阵亡、投降或未登顶退图即判负（DNF）。</li>
          <li>开赛 15 秒后支持 30 秒双人投票换图 / 平局，通过即本局作废不计分。</li>
          <li>结算前全程盲打遮蔽，参赛视角强制隐藏对手 3D 幽灵与物品栏。</li>
          <li>双方客户端签名共识 + 原版 RankedPeak 后端交叉验证 + 完整性摘要校验。</li>
          <li>自定义规则房间、未授权模组与异常完整性（如强制胜利 / 传送）将被拦截并作废。</li>
        </ul>
      </div>
      <div>
        <h3>PCSR 昵称与展示名</h3>
        <ul class="rule-list">
          <li>展示名口径为 <strong>PCSR 昵称 &gt; Steam 名 &gt; 匿名攀登者</strong>，所有榜单、战报与资料卡统一使用。</li>
          <li>PCSR 昵称 2–16 个字符，支持字母、数字、空格与 <span class="mono">_ - . ·</span>，全服唯一，每 31 天（一个月）可改一次。</li>
          <li>留空即沿用 Steam 昵称；昵称与个人档案可在游戏内「玩家档案 → 偏好设置」中修改。</li>
          <li>网站、游戏内面板、战报与聊天系统消息均以同一套 PCSR 昵称口径展示。</li>
        </ul>
      </div>
    </div>
  </section>`;
}
