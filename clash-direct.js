// 墨流听写 · Clash Verge 全局扩展脚本（clash-direct.js）
//
// 用途：把 api.siliconflow.cn 与 api.deepseek.com 两条 DOMAIN 规则置顶为
//       DIRECT（直连），识别接口的流量不经过代理节点。
// 安装：打开 Clash Verge / Clash Verge Rev 的「订阅」页，点右上角
//       「全局扩展脚本」，新建空白脚本，把本文件全部内容粘贴进去并保存。
//       对机器上当前全部订阅生效，无需逐个订阅配置；切换或更新订阅后
//       会自动重新执行。
//
// 合并规则（幂等，可反复执行）：
//   1. 先删除规则列表中已有的这两条 DIRECT 规则（字符串或数组写法、
//      大小写与空格差异都能识别），因此重复保存脚本、切换或更新订阅
//      都不会出现重复条目；
//   2. 把两条规则插到 config.rules 最顶端；
//   3. 其余原有规则一律保留不动。Clash 自上而下首条命中，这两个域名
//      始终直连，原有针对它们的规则只被压在下面、不会被删除。
//
// 局限：只作用于真正经过 Clash 的流量（系统代理模式覆盖读系统代理的
// 软件，TUN 模式才接近整机）；Clash 未运行时本脚本无效；更底层的 VPN、
// 路由器或其他代理链不受影响。详见迁移包内 PORTABLE.md「网络与代理」。

var DIRECT_RULES = [
    "DOMAIN,api.siliconflow.cn,DIRECT",
    "DOMAIN,api.deepseek.com,DIRECT"
];

function ruleKey(rule) {
    // 统一成无空格的小写 "domain,host,direct" 再比较。
    if (typeof rule === "string") {
        return rule.replace(/\s+/g, "").toLowerCase();
    }
    if (rule && typeof rule.join === "function") {
        return rule.join(",").replace(/\s+/g, "").toLowerCase();
    }
    // 识别不了的条目加前缀，保证永远不会误判为待删除规则。
    return "\u0000" + rule;
}

function main(config) {
    if (!config || typeof config !== "object") {
        return config;
    }
    var wanted = {};
    for (var i = 0; i < DIRECT_RULES.length; i++) {
        wanted[ruleKey(DIRECT_RULES[i])] = true;
    }
    var kept = [];
    if (Object.prototype.toString.call(config.rules) === "[object Array]") {
        for (var j = 0; j < config.rules.length; j++) {
            if (!wanted[ruleKey(config.rules[j])]) {
                kept.push(config.rules[j]);
            }
        }
    }
    config.rules = DIRECT_RULES.concat(kept);
    return config;
}
