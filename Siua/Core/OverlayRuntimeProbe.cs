using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Playwright;
using Siua.Common;

namespace Siua.Core;

/// <summary>探测到的遮罩内可点击安全控件。</summary>
public sealed record DetectedOverlayAction(
    string Selector,
    string Text,
    string AriaLabel,
    bool NeedsTextFallback,
    bool IsSubmitLike,
    bool IsCloseLike)
{
    public string DisplayLabel
    {
        get
        {
            var label = !string.IsNullOrWhiteSpace(Text)
                ? Text
                : !string.IsNullOrWhiteSpace(AriaLabel)
                    ? AriaLabel
                    : Selector;
            if (label.Length > 28)
                label = label[..28] + "…";
            return $"{label} ({Selector})";
        }
    }
}

/// <summary>浏览器运行时几何与命中探测发现的可见遮罩候选项。</summary>
public sealed record DetectedOverlayCandidate(
    string FrameUrl,
    bool IsMainFrame,
    string ContainerSelector,
    string Title,
    string PreviewText,
    string OuterHtml,
    bool IsHitAtCenter,
    double ZIndex,
    double AreaRatio,
    bool IsQuizLike,
    bool IsProtected,
    IReadOnlyList<DetectedOverlayAction> Actions);

/// <summary>手动关闭遮罩的录制会话句柄。</summary>
public sealed class ManualOverlayRecordingHandle
{
    internal ManualOverlayRecordingHandle(
        IFrame frame,
        string token,
        string containerSelector,
        string title,
        string outerHtml,
        bool isProtected)
    {
        Frame = frame;
        Token = token;
        ContainerSelector = containerSelector;
        Title = title;
        OuterHtml = outerHtml;
        IsProtected = isProtected;
    }

    internal IFrame Frame { get; }
    internal string Token { get; }
    public string ContainerSelector { get; }
    public string Title { get; }
    public string OuterHtml { get; }
    public bool IsProtected { get; }
}

/// <summary>浏览器内点击拾取模式的结果。</summary>
public sealed record PickerSelectionResult(
    bool Cancelled,
    string? ErrorMessage,
    OverlayRule? Rule,
    string? Summary);

/// <summary>提供浏览器运行时遮罩探测、手动关闭无感录制与浏览器内点击拾取能力。</summary>
public static class OverlayRuntimeProbe
{
    private const string SharedDomHelperJs = """
        (() => {
            const PROTECTED_TOKENS = ['scoreTipBox', 'exam-confirm', 'dialog-has-ai-training-btn', 'examPaper_box', 'operateBtn_box'];
            const PROTECTED_TEXT = ['人脸识别', '确认提交', '提交试卷', '交卷确认', '请输入验证码', '图形验证码'];
            const RISKY_TEXT = ['不再提示', '已绑定', '去绑定', '立即绑定', '立即购买', '去购买', '开通', '练一练', '提交作业', '提交试卷', '交卷', '退出登录', '退出课程', '去认证', '人脸识别'];
            const OVERLAY_TOKENS = ['overlay', 'modal', 'dialog', 'popup', 'mask', 'pop-box', 'popdiv', 'alert-box', 'notice-box', 'layui-layer', 'playtopic', 'exercise-dialog', 'dialog-warn', 'dialog-read', 'maskdiv', 'toast', 'layer-shade'];
            const GENERIC_CLASSES = new Set([
                'el-overlay', 'el-dialog__wrapper', 'el-dialog', 'el-dialog__body', 'el-message-box__wrapper',
                'el-message-box', 'ant-modal-wrap', 'ant-modal', 'ant-modal-content', 'van-overlay', 'van-popup',
                'modal', 'modal-dialog', 'modal-content', 'dialog', 'popup', 'mask', 'overlay', 'v-modal',
                'active', 'show', 'open', 'visible', 'in', 'fade', 'flex', 'block', 'inline', 'inline-block',
                'hidden', 'clearfix', 'center', 'wrapper', 'container', 'content', 'box', 'inner'
            ]);
            const DISMISS_WORDS = ['下次再说', '稍后提醒', '稍后再说', '稍后', '我知道了', '知道了', '已知晓', '我已知晓', '关闭', '跳过', '忽略', '暂不', '继续学习', '继续观看', '继续播放', '继续', '取消', 'close', 'dismiss', 'skip', 'later', 'cancel', '×', '✕', '✖'];
            const CONFIRM_WORDS = ['确定', '确认', '好的', '明白', '收到', 'ok', 'confirm'];
            const SUBMIT_WORDS = ['提交作答', '提交答案', '提交', '完成答题', '下一题', 'submit'];

            function normText(v) {
                return (v || '').replace(/\s+/g, ' ').trim();
            }

            function isPickerUi(el) {
                return !!(el && el.closest && el.closest('[data-siua-overlay-picker="1"]'));
            }

            function isStableId(id) {
                if (!id || id.length > 48) return false;
                if (/^\d+$/.test(id)) return false;
                if (/^(el-id-|el-popper-|radix-|headlessui-|mui-|antd-|rc_select_|v-)\d*/i.test(id) && /\d{2,}/.test(id)) return false;
                if (/^[0-9a-f]{8,}$/i.test(id)) return false;
                if (/_\d{5,}$/.test(id)) return false;
                return /^[a-zA-Z_-][a-zA-Z0-9_-]*$/.test(id);
            }

            function escIdent(s) {
                if (typeof CSS !== 'undefined' && typeof CSS.escape === 'function') return CSS.escape(s);
                return s.replace(/([^a-zA-Z0-9_-])/g, '\\$1');
            }

            function escAttr(s) {
                return (s || '').replace(/\\/g, '\\\\').replace(/'/g, "\\'");
            }

            function isVisible(el) {
                if (!el || el.nodeType !== 1 || isPickerUi(el)) return false;
                if (el.hasAttribute('hidden') || el.getAttribute('aria-hidden') === 'true') return false;
                const style = getComputedStyle(el);
                if (!style || style.display === 'none' || style.visibility === 'hidden' || parseFloat(style.opacity || '1') <= 0.05) return false;
                const rect = el.getBoundingClientRect();
                if (!rect || rect.width < 1 || rect.height < 1) return false;
                return el.getClientRects().length > 0;
            }

            function intersectsViewport(rect) {
                const vw = window.innerWidth || document.documentElement.clientWidth || 1280;
                const vh = window.innerHeight || document.documentElement.clientHeight || 720;
                return rect.right > 0 && rect.bottom > 0 && rect.left < vw && rect.top < vh;
            }

            function isProtectedElement(el) {
                if (!el) return true;
                let cur = el;
                while (cur && cur.nodeType === 1) {
                    const idCls = ((cur.id || '') + ' ' + (typeof cur.className === 'string' ? cur.className : '')).toLowerCase();
                    for (const tok of PROTECTED_TOKENS) {
                        if (idCls.includes(tok.toLowerCase())) return true;
                    }
                    cur = cur.parentElement;
                }
                if (el.querySelector('input[type="password"]')) return true;
                const txt = normText(el.innerText || el.textContent || '');
                for (const p of PROTECTED_TEXT) {
                    if (txt.includes(p)) return true;
                }
                return false;
            }

            function isRiskyText(txt) {
                const lower = normText(txt).toLowerCase();
                if (!lower) return false;
                return RISKY_TEXT.some(k => lower.includes(k.toLowerCase()));
            }

            function getClassList(el) {
                if (!el || typeof el.className !== 'string') return [];
                return el.className.split(/\s+/).map(s => s.trim()).filter(Boolean);
            }

            function scoreClass(c) {
                const l = c.toLowerCase();
                let s = c.length;
                if (/(close|guanbi|later|dialog|topic|option|choice|exercise|popup|modal|warn|notice|overlay|mask)/.test(l)) s += 40;
                if (/^(is-|el-button--)/.test(l) || l === 'btn' || l === 'button' || l === 'icon') s -= 12;
                return s;
            }

            function isSafeClass(c) {
                if (!c || c.length > 48) return false;
                if (/^(active|show|open|visible|focus|hover|selected|checked|disabled|is-|ng-|v-enter|v-leave)/i.test(c)) return false;
                if (/\d{5,}/.test(c)) return false;
                return /^[a-zA-Z_-][a-zA-Z0-9_-]*$/.test(c);
            }

            function buildContainerSelector(el) {
                if (!el || el.nodeType !== 1) return '';
                if (isStableId(el.id)) return '#' + escIdent(el.id);

                const classes = getClassList(el).filter(isSafeClass);
                const specific = classes.filter(c => !GENERIC_CLASSES.has(c.toLowerCase())).sort((a, b) => scoreClass(b) - scoreClass(a));
                if (specific.length > 0) {
                    const primary = '.' + escIdent(specific[0]);
                    try {
                        const matched = document.querySelectorAll(primary);
                        if (matched.length === 1) return primary;
                    } catch {}
                    if (specific.length >= 2) {
                        const combo = '.' + escIdent(specific[0]) + '.' + escIdent(specific[1]);
                        try {
                            if (document.querySelectorAll(combo).length === 1) return combo;
                        } catch {}
                    }
                    const aria = normText(el.getAttribute('aria-label'));
                    if (aria && aria.length <= 32) {
                        const withAria = primary + "[aria-label='" + escAttr(aria) + "']";
                        try {
                            if (document.querySelectorAll(withAria).length === 1) return withAria;
                        } catch {}
                    }
                    return primary;
                }

                const aria = normText(el.getAttribute('aria-label'));
                if (aria && aria.length <= 32) {
                    return el.tagName.toLowerCase() + "[aria-label='" + escAttr(aria) + "']";
                }
                const role = normText(el.getAttribute('role'));
                if (role) return "[role='" + escAttr(role) + "']";
                if (classes.length > 0) return '.' + escIdent(classes[0]);
                return '';
            }

            function buildControlSelector(el, container) {
                if (!el || el.nodeType !== 1) return { selector: '', needsText: false };
                if (isStableId(el.id)) return { selector: '#' + escIdent(el.id), needsText: false };
                const classes = getClassList(el).filter(isSafeClass);
                const specific = classes.filter(c => !GENERIC_CLASSES.has(c.toLowerCase())).sort((a, b) => scoreClass(b) - scoreClass(a));
                if (specific.length > 0) {
                    const sel = '.' + escIdent(specific[0]);
                    try {
                        if (container && container.querySelectorAll(sel).length === 1)
                            return { selector: sel, needsText: false };
                    } catch {}
                    return { selector: sel, needsText: normText(el.innerText || el.textContent || '').length > 0 };
                }
                const aria = normText(el.getAttribute('aria-label'));
                if (aria && aria.length <= 32) {
                    return { selector: el.tagName.toLowerCase() + "[aria-label='" + escAttr(aria) + "']", needsText: false };
                }
                if (classes.length > 0) return { selector: '.' + escIdent(classes[0]), needsText: true };
                return { selector: el.tagName.toLowerCase(), needsText: true };
            }

            function isInteractiveElement(el) {
                if (!isVisible(el)) return false;
                const tag = el.tagName.toLowerCase();
                if (tag === 'button' || tag === 'a') return true;
                if ((el.getAttribute('role') || '').toLowerCase() === 'button') return true;
                if (el.hasAttribute('onclick')) return true;
                if (tag === 'input' && ['button', 'submit', 'radio', 'checkbox'].includes((el.getAttribute('type') || '').toLowerCase())) return true;
                if (['div', 'span', 'i', 'img', 'svg', 'li', 'label'].includes(tag)) {
                    const cls = getClassList(el).join(' ').toLowerCase();
                    if (/(btn|button|close|guanbi|later|cancel|skip|confirm|header-icon|option|topic-item|choice|el-radio|el-checkbox)/.test(cls)) return true;
                    const st = getComputedStyle(el);
                    if (st && st.cursor === 'pointer' && normText(el.innerText || el.textContent || '').length <= 30) return true;
                }
                return false;
            }

            function unwrapContainer(el) {
                let cur = el;
                for (let depth = 0; depth < 4; depth++) {
                    const cls = getClassList(cur);
                    const isGeneric = cls.length === 0 || cls.every(c => GENERIC_CLASSES.has(c.toLowerCase()));
                    if (!isGeneric && isStableId(cur.id)) break;
                    const visChildren = Array.from(cur.children).filter(c => isVisible(c));
                    if (visChildren.length !== 1) break;
                    const child = visChildren[0];
                    const cCls = getClassList(child);
                    const childMoreSpecific = isStableId(child.id) || cCls.some(c => !GENERIC_CLASSES.has(c.toLowerCase()));
                    if (isGeneric && childMoreSpecific && Array.from(child.querySelectorAll('*')).some(isInteractiveElement)) {
                        cur = child;
                        continue;
                    }
                    if (isGeneric) {
                        const grand = Array.from(child.children).filter(c => isVisible(c));
                        if (grand.length === 1) {
                            const g = grand[0];
                            const gCls = getClassList(g);
                            if ((isStableId(g.id) || gCls.some(c => !GENERIC_CLASSES.has(c.toLowerCase()))) &&
                                Array.from(g.querySelectorAll('*')).some(isInteractiveElement)) {
                                cur = g;
                                continue;
                            }
                        }
                    }
                    break;
                }
                return cur;
            }

            function hasOverlaySignal(el) {
                if (!el || el.nodeType !== 1) return false;
                const tag = el.tagName.toLowerCase();
                if (tag === 'html' || tag === 'body' || tag === 'head' || tag === 'script' || tag === 'style') return false;
                if (tag === 'dialog' && el.hasAttribute('open')) return true;
                const role = (el.getAttribute('role') || '').toLowerCase();
                if (role === 'dialog' || role === 'alertdialog') return true;
                if (el.getAttribute('aria-modal') === 'true') return true;
                const idCls = ((el.id || '') + ' ' + getClassList(el).join(' ')).toLowerCase();
                if (OVERLAY_TOKENS.some(t => idCls.includes(t))) return true;
                const st = getComputedStyle(el);
                if (st) {
                    const pos = st.position;
                    const zi = parseFloat(st.zIndex || '0') || 0;
                    if ((pos === 'fixed' || pos === 'sticky') && (zi >= 10 || OVERLAY_TOKENS.some(t => idCls.includes(t)))) return true;
                    if (pos === 'fixed') return true;
                    if (pos === 'absolute' && zi >= 50) return true;
                }
                return false;
            }

            function findContainerAncestor(el) {
                let cur = el;
                let best = null;
                while (cur && cur.nodeType === 1 && cur !== document.body && cur !== document.documentElement) {
                    if (hasOverlaySignal(cur) && isVisible(cur)) {
                        const rect = cur.getBoundingClientRect();
                        if (rect.width >= 90 && rect.height >= 40) {
                            best = cur;
                            const cls = getClassList(cur);
                            const specific = cls.some(c => !GENERIC_CLASSES.has(c.toLowerCase())) || isStableId(cur.id);
                            if (specific) break;
                        }
                    }
                    cur = cur.parentElement;
                }
                if (best) return unwrapContainer(best);
                // 回退：找最近的独立块级容器
                cur = el ? el.parentElement : null;
                while (cur && cur !== document.body && cur !== document.documentElement) {
                    const rect = cur.getBoundingClientRect();
                    if (rect.width >= 140 && rect.height >= 60 && (buildContainerSelector(cur) !== '')) {
                        return cur;
                    }
                    cur = cur.parentElement;
                }
                return null;
            }

            return {
                normText, isPickerUi, isStableId, isVisible, intersectsViewport, isProtectedElement, isRiskyText,
                getClassList, buildContainerSelector, buildControlSelector, isInteractiveElement,
                unwrapContainer, hasOverlaySignal, findContainerAncestor,
                DISMISS_WORDS, CONFIRM_WORDS, SUBMIT_WORDS
            };
        })()
        """;

    // Playwright EvaluateAsync 执行单表达式，将共享辅助器包裹在 IIFE 中。
    private static string BuildFrameScript(string bodyJs) =>
        $$"""
        (arg) => {
            const H = {{SharedDomHelperJs}};
            {{bodyJs}}
        }
        """;

    private static string BuildElementScript(string bodyJs) =>
        $$"""
        (el, arg) => {
            const H = {{SharedDomHelperJs}};
            {{bodyJs}}
        }
        """;

    private static readonly string ScanFrameScript = BuildFrameScript("""
        const vw = window.innerWidth || document.documentElement.clientWidth || 1280;
        const vh = window.innerHeight || document.documentElement.clientHeight || 720;
        const viewportArea = Math.max(1, vw * vh);
        const hitContainers = new Set();
        const points = [
            [vw * 0.5, vh * 0.5],
            [vw * 0.25, vh * 0.25], [vw * 0.75, vh * 0.25],
            [vw * 0.25, vh * 0.5],  [vw * 0.75, vh * 0.5],
            [vw * 0.25, vh * 0.75], [vw * 0.75, vh * 0.75]
        ];
        document.querySelectorAll('video, .video-js, #vjs_container_html5_api').forEach(v => {
            const r = v.getBoundingClientRect();
            if (r && r.width > 40 && r.height > 40) {
                points.push([r.left + r.width / 2, r.top + r.height / 2]);
            }
        });
        for (const [x, y] of points) {
            if (x < 0 || y < 0 || x >= vw || y >= vh) continue;
            const hit = document.elementFromPoint(x, y);
            if (!hit || H.isPickerUi(hit)) continue;
            const c = H.findContainerAncestor(hit);
            if (c) hitContainers.add(c);
        }

        const candidateSet = new Set(hitContainers);
        document.querySelectorAll('*').forEach(el => {
            if (!H.hasOverlaySignal(el) || !H.isVisible(el)) return;
            const rect = el.getBoundingClientRect();
            if (rect.width < 100 || rect.height < 40 || !H.intersectsViewport(rect)) return;
            const unwrapped = H.unwrapContainer(el);
            if (H.isVisible(unwrapped)) candidateSet.add(unwrapped);
        });

        const seenSelectors = new Set();
        const results = [];

        for (const el of candidateSet) {
            if (!H.isVisible(el)) continue;
            const rect = el.getBoundingClientRect();
            if (rect.width < 100 || rect.height < 40 || !H.intersectsViewport(rect)) continue;
            if (H.isProtectedElement(el)) continue;

            const selector = H.buildContainerSelector(el);
            if (!selector || seenSelectors.has(selector)) continue;

            // 收集容器内的安全可交互动作按钮
            const actions = [];
            const seenActionKey = new Set();
            const allInteractives = Array.from(el.querySelectorAll('*')).filter(H.isInteractiveElement);
            for (const ctrl of allInteractives) {
                const interactiveAncestor = ctrl.parentElement ? ctrl.parentElement.closest('button, a, [role="button"]') : null;
                if (interactiveAncestor && el.contains(interactiveAncestor)) continue;
                const txt = H.normText(ctrl.innerText || ctrl.textContent || '');
                const aria = H.normText(ctrl.getAttribute('aria-label') || ctrl.getAttribute('title') || '');
                if (H.isRiskyText(txt) || H.isRiskyText(aria)) continue;
                const cls = H.getClassList(ctrl).join(' ').toLowerCase();
                if (/(option|topic-item|answer-item|choice|el-radio|el-checkbox)/.test(cls)) continue;
                const built = H.buildControlSelector(ctrl, el);
                if (!built.selector) continue;
                const key = built.selector + '|' + (built.needsText ? txt : '');
                if (seenActionKey.has(key)) continue;
                seenActionKey.add(key);

                const combined = (txt + ' ' + aria + ' ' + cls).toLowerCase();
                const isSubmit = H.SUBMIT_WORDS.some(w => combined.includes(w.toLowerCase()));
                const isClose = H.DISMISS_WORDS.some(w => combined.includes(w.toLowerCase())) ||
                    H.CONFIRM_WORDS.some(w => combined.includes(w.toLowerCase())) ||
                    /(close|guanbi|later|cancel|skip|header-icon|dismiss)/.test(cls);
                let score = 0;
                if (isClose) score += 60;
                if (isSubmit) score += 45;
                if (ctrl.tagName.toLowerCase() === 'button') score += 15;
                if (!txt && !aria) score -= 5;
                actions.push({
                    selector: built.selector,
                    text: txt.slice(0, 40),
                    ariaLabel: aria.slice(0, 40),
                    needsTextFallback: built.needsText,
                    isSubmitLike: isSubmit,
                    isCloseLike: isClose,
                    _score: score
                });
            }

            const optionInputs = el.querySelectorAll('input[type="radio"], input[type="checkbox"]').length;
            const optionClasses = el.querySelectorAll('.topic-item, .answer-item, .option-item, .option, .choice, .el-radio, .el-checkbox').length;
            const isQuizLike = optionInputs >= 2 || optionClasses >= 2;
            if (actions.length === 0 && !isQuizLike) continue;

            seenSelectors.add(selector);
            actions.sort((a, b) => b._score - a._score);

            const st = getComputedStyle(el);
            let zi = parseFloat(st ? st.zIndex : '0');
            if (!Number.isFinite(zi)) {
                let p = el.parentElement;
                while (p && p !== document.body) {
                    const pzi = parseFloat(getComputedStyle(p).zIndex || 'NaN');
                    if (Number.isFinite(pzi)) { zi = pzi; break; }
                    p = p.parentElement;
                }
            }
            if (!Number.isFinite(zi)) zi = 0;

            const titleEl = el.querySelector('h1, h2, h3, h4, [class*="title"], [class*="header"]');
            const title = H.normText((el.getAttribute('aria-label') || '') || (titleEl ? titleEl.innerText : '')).slice(0, 32);
            const rawText = H.normText(el.innerText || el.textContent || '');
            const previewText = rawText.slice(0, 120);
            let outerHtml = el.outerHTML || '';
            if (outerHtml.length > 40000) outerHtml = outerHtml.slice(0, 40000);

            results.push({
                containerSelector: selector,
                title: title || selector,
                previewText: previewText || '(无文本内容)',
                outerHtml,
                isHitAtCenter: hitContainers.has(el),
                zIndex: zi,
                areaRatio: Math.min(1, (rect.width * rect.height) / viewportArea),
                isQuizLike,
                isProtected: false,
                actions: actions.slice(0, 8).map(a => ({
                    selector: a.selector,
                    text: a.text,
                    ariaLabel: a.ariaLabel,
                    needsTextFallback: a.needsTextFallback,
                    isSubmitLike: a.isSubmitLike,
                    isCloseLike: a.isCloseLike
                }))
            });
        }

        results.sort((a, b) => {
            if (a.isHitAtCenter !== b.isHitAtCenter) return a.isHitAtCenter ? -1 : 1;
            if (a.zIndex !== b.zIndex) return b.zIndex - a.zIndex;
            return b.actions.length - a.actions.length;
        });
        return results;
        """);

    private static readonly string StartRecordScript = BuildElementScript("""
        const target = el;
        const token = arg;
        if (!target || target.nodeType !== 1) return null;
        const container = H.unwrapContainer(target);
        const containerSelector = H.buildContainerSelector(container) || H.buildContainerSelector(target);
        if (!containerSelector) return null;
        const isProtected = H.isProtectedElement(container);
        let outerHtml = container.outerHTML || '';
        if (outerHtml.length > 40000) outerHtml = outerHtml.slice(0, 40000);
        const titleEl = container.querySelector('h1, h2, h3, h4, [class*="title"], [class*="header"]');
        const title = H.normText(container.getAttribute('aria-label') || (titleEl ? titleEl.innerText : '')).slice(0, 32);

        window.__siuaOverlayRecorders = window.__siuaOverlayRecorders || {};
        const clicks = [];
        const onClick = (ev) => {
            const raw = ev.target && ev.target.nodeType === 1 ? ev.target : (ev.target ? ev.target.parentElement : null);
            if (!raw || H.isPickerUi(raw)) return;
            const clickable = raw.closest('button, a, [role="button"], input, label, [onclick], [class*="btn"], [class*="option"], [class*="topic-item"], [class*="choice"], [class*="close"], [class*="guanbi"], [class*="header-icon"]') || raw;
            if (!container.contains(clickable)) return;
            const built = H.buildControlSelector(clickable, container);
            const txt = H.normText(clickable.innerText || clickable.textContent || '').slice(0, 40);
            const aria = H.normText(clickable.getAttribute('aria-label') || clickable.getAttribute('title') || '').slice(0, 40);
            const cls = H.getClassList(clickable).join(' ').toLowerCase();
            const isOptionLike = /(option|topic-item|answer-item|choice|el-radio|el-checkbox)/.test(cls) ||
                !!clickable.querySelector('input[type="radio"], input[type="checkbox"]') ||
                (clickable.tagName.toLowerCase() === 'input' && ['radio', 'checkbox'].includes((clickable.getAttribute('type') || '').toLowerCase()));
            const combined = (txt + ' ' + aria + ' ' + cls).toLowerCase();
            const isSubmitLike = H.SUBMIT_WORDS.some(w => combined.includes(w.toLowerCase()));
            const isCloseLike = H.DISMISS_WORDS.some(w => combined.includes(w.toLowerCase())) ||
                H.CONFIRM_WORDS.some(w => combined.includes(w.toLowerCase())) ||
                /(close|guanbi|later|cancel|skip|header-icon)/.test(cls);
            clicks.push({
                selector: built.selector,
                text: txt,
                ariaLabel: aria,
                needsTextFallback: built.needsText,
                isOptionLike,
                isSubmitLike,
                isCloseLike,
                isRisky: H.isRiskyText(txt) || H.isRiskyText(aria)
            });
        };
        container.addEventListener('click', onClick, true);
        window.__siuaOverlayRecorders[token] = {
            clicks,
            cleanup: () => {
                try { container.removeEventListener('click', onClick, true); } catch {}
                delete window.__siuaOverlayRecorders[token];
            }
        };
        return { containerSelector, title, outerHtml, isProtected };
        """);

    private static readonly string FinishRecordScript = """
        (token) => {
            const store = window.__siuaOverlayRecorders;
            if (!store || !store[token]) return [];
            const rec = store[token];
            const clicks = rec.clicks.slice();
            rec.cleanup();
            return clicks;
        }
        """;

    private static readonly string InstallPickerScript = BuildFrameScript("""
        const token = arg.token;
        const isMain = !!arg.isMain;
        const initialKind = arg.initialKind || 'auto';
        window.__siuaPickers = window.__siuaPickers || {};
        if (window.__siuaPickers[token]) {
            try { window.__siuaPickers[token].cleanup(); } catch {}
        }

        const state = {
            kind: initialKind,
            step: 1,
            optionPick: null,
            finishRequested: false,
            result: null
        };

        const hoverCtrlBox = document.createElement('div');
        hoverCtrlBox.setAttribute('data-siua-overlay-picker', '1');
        hoverCtrlBox.style.cssText = 'position:fixed;pointer-events:none;z-index:2147483645;border:2px solid #3B82F6;background:rgba(59,130,246,0.12);border-radius:6px;display:none;box-sizing:border-box;';

        const hoverContainerBox = document.createElement('div');
        hoverContainerBox.setAttribute('data-siua-overlay-picker', '1');
        hoverContainerBox.style.cssText = 'position:fixed;pointer-events:none;z-index:2147483644;border:2px dashed #22A35A;background:rgba(34,163,90,0.05);border-radius:10px;display:none;box-sizing:border-box;';

        document.documentElement.appendChild(hoverContainerBox);
        document.documentElement.appendChild(hoverCtrlBox);

        let hudBar = null;
        let hudStatus = null;
        let hudModeBtn = null;
        let hudFinishBtn = null;

        function refreshHudText() {
            if (!hudBar) return;
            const kindText = state.kind === 'quiz' ? '答题遮罩' : (state.kind === 'close' ? '普通关闭' : '自动识别');
            if (hudModeBtn) hudModeBtn.textContent = '模式：' + kindText;
            if (hudFinishBtn) hudFinishBtn.style.display = (state.kind === 'quiz' && state.step === 2) ? 'inline-flex' : 'none';
            if (hudStatus) {
                if (state.kind === 'quiz') {
                    hudStatus.textContent = state.step === 1
                        ? '答题拾取 第1/2步：请在页面上点击【题目选项】'
                        : '答题拾取 第2/2步：请点击【提交/关闭按钮】（或点右侧「完成拾取」）';
                } else {
                    hudStatus.textContent = '点击拾取模式：移动鼠标高亮目标遮罩，点击要拦截的【关闭/确认按钮】';
                }
            }
        }

        if (isMain) {
            hudBar = document.createElement('div');
            hudBar.setAttribute('data-siua-overlay-picker', '1');
            hudBar.style.cssText = [
                'position:fixed', 'top:14px', 'left:50%', 'transform:translateX(-50%)',
                'z-index:2147483647', 'display:flex', 'align-items:center', 'gap:10px',
                'padding:10px 14px', 'border-radius:12px',
                'background:#FFFFFF', 'color:#1C1C1C', 'border:1px solid #D6D6D6',
                'box-shadow:0 10px 30px rgba(0,0,0,0.16)',
                'font-family:"Segoe UI Variable Text","Microsoft YaHei UI",sans-serif',
                'font-size:13px', 'line-height:1.35', 'max-width:92vw'
            ].join(';');

            const dot = document.createElement('span');
            dot.setAttribute('data-siua-overlay-picker', '1');
            dot.style.cssText = 'width:8px;height:8px;border-radius:999px;background:#3B82F6;flex-shrink:0;';

            hudStatus = document.createElement('span');
            hudStatus.setAttribute('data-siua-overlay-picker', '1');
            hudStatus.style.cssText = 'font-weight:600;color:#1C1C1C;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;max-width:480px;';

            hudModeBtn = document.createElement('button');
            hudModeBtn.type = 'button';
            hudModeBtn.setAttribute('data-siua-overlay-picker', '1');
            hudModeBtn.style.cssText = 'height:28px;padding:0 10px;border-radius:999px;border:1px solid #D6D6D6;background:#F8F8F9;color:#1C1C1C;font-size:12px;cursor:pointer;flex-shrink:0;';
            hudModeBtn.onclick = (e) => {
                e.preventDefault(); e.stopPropagation();
                state.kind = state.kind === 'quiz' ? 'close' : 'quiz';
                state.step = 1;
                state.optionPick = null;
                state.finishRequested = false;
                refreshHudText();
            };

            hudFinishBtn = document.createElement('button');
            hudFinishBtn.type = 'button';
            hudFinishBtn.textContent = '完成拾取';
            hudFinishBtn.setAttribute('data-siua-overlay-picker', '1');
            hudFinishBtn.style.cssText = 'height:28px;padding:0 12px;border-radius:999px;border:none;background:#1C1C1C;color:#FFFFFF;font-size:12px;font-weight:600;cursor:pointer;display:none;flex-shrink:0;';
            hudFinishBtn.onclick = (e) => {
                e.preventDefault(); e.stopPropagation();
                if (state.optionPick) {
                    state.result = { status: 'done', kind: 'quiz', primary: state.optionPick, secondary: null };
                } else {
                    state.finishRequested = true;
                }
            };

            const cancelBtn = document.createElement('button');
            cancelBtn.type = 'button';
            cancelBtn.textContent = '取消 (Esc)';
            cancelBtn.setAttribute('data-siua-overlay-picker', '1');
            cancelBtn.style.cssText = 'height:28px;padding:0 10px;border-radius:999px;border:1px solid #D6D6D6;background:#FFFFFF;color:#555555;font-size:12px;cursor:pointer;flex-shrink:0;';
            cancelBtn.onclick = (e) => {
                e.preventDefault(); e.stopPropagation();
                state.result = { status: 'cancelled' };
            };

            hudBar.appendChild(dot);
            hudBar.appendChild(hudStatus);
            hudBar.appendChild(hudModeBtn);
            hudBar.appendChild(hudFinishBtn);
            hudBar.appendChild(cancelBtn);
            document.documentElement.appendChild(hudBar);
            refreshHudText();
        }

        function setBox(box, el) {
            if (!el || !H.isVisible(el)) { box.style.display = 'none'; return; }
            const r = el.getBoundingClientRect();
            box.style.display = 'block';
            box.style.left = Math.max(0, r.left) + 'px';
            box.style.top = Math.max(0, r.top) + 'px';
            box.style.width = Math.max(4, r.width) + 'px';
            box.style.height = Math.max(4, r.height) + 'px';
        }

        const onMouseMove = (ev) => {
            const raw = ev.target && ev.target.nodeType === 1 ? ev.target : null;
            if (!raw || H.isPickerUi(raw)) {
                hoverCtrlBox.style.display = 'none';
                hoverContainerBox.style.display = 'none';
                return;
            }
            const ctrl = raw.closest('button, a, [role="button"], input, label, [onclick], [class*="btn"], [class*="option"], [class*="topic-item"], [class*="choice"], [class*="close"], [class*="guanbi"], [class*="header-icon"]') || raw;
            const container = H.findContainerAncestor(ctrl) || H.findContainerAncestor(raw);
            setBox(hoverCtrlBox, ctrl);
            setBox(hoverContainerBox, container);
        };

        const onClick = (ev) => {
            const raw = ev.target && ev.target.nodeType === 1 ? ev.target : null;
            if (!raw || H.isPickerUi(raw)) return;
            ev.preventDefault();
            ev.stopImmediatePropagation();

            const ctrl = raw.closest('button, a, [role="button"], input, label, [onclick], [class*="btn"], [class*="option"], [class*="topic-item"], [class*="choice"], [class*="close"], [class*="guanbi"], [class*="header-icon"]') || raw;
            const container = H.findContainerAncestor(ctrl) || H.findContainerAncestor(raw);
            if (!container) {
                if (hudStatus) hudStatus.textContent = '未识别到遮罩容器，请点击弹窗内部按钮或选项';
                return;
            }

            const containerSelector = H.buildContainerSelector(container);
            const builtCtrl = H.buildControlSelector(ctrl, container);
            const txt = H.normText(ctrl.innerText || ctrl.textContent || '').slice(0, 40);
            const aria = H.normText(ctrl.getAttribute('aria-label') || ctrl.getAttribute('title') || '').slice(0, 40);
            const cls = H.getClassList(ctrl).join(' ').toLowerCase();
            const titleEl = container.querySelector('h1, h2, h3, h4, [class*="title"], [class*="header"]');
            const title = H.normText(container.getAttribute('aria-label') || (titleEl ? titleEl.innerText : '')).slice(0, 32);
            let outerHtml = container.outerHTML || '';
            if (outerHtml.length > 40000) outerHtml = outerHtml.slice(0, 40000);
            const isProtected = H.isProtectedElement(container);
            const isRisky = H.isRiskyText(txt) || H.isRiskyText(aria);
            const isOptionLike = /(option|topic-item|answer-item|choice|el-radio|el-checkbox)/.test(cls) ||
                !!ctrl.querySelector('input[type="radio"], input[type="checkbox"]');
            const combined = (txt + ' ' + aria + ' ' + cls).toLowerCase();
            const isSubmitLike = H.SUBMIT_WORDS.some(w => combined.includes(w.toLowerCase()));

            const pick = {
                containerSelector,
                controlSelector: builtCtrl.selector,
                controlText: txt,
                ariaLabel: aria,
                needsTextFallback: builtCtrl.needsText,
                title,
                outerHtml,
                isProtected,
                isRisky,
                isOptionLike,
                isSubmitLike
            };

            if (isProtected) {
                state.result = { status: 'error', message: '该元素属于成绩或交卷确认弹窗，系统已保护不予拾取' };
                return;
            }
            if (isRisky) {
                if (hudStatus) hudStatus.textContent = '已拦截风险按钮（不再提示/交卷/购买等），请选择安全关闭或选项';
                return;
            }

            const effectiveKind = state.kind === 'auto' ? (isOptionLike ? 'quiz' : 'close') : state.kind;
            if (effectiveKind === 'quiz') {
                if (state.step === 1) {
                    state.kind = 'quiz';
                    state.optionPick = pick;
                    state.step = 2;
                    refreshHudText();
                    return;
                }
                state.result = { status: 'done', kind: 'quiz', primary: state.optionPick || pick, secondary: pick };
                return;
            }

            state.result = { status: 'done', kind: 'close', primary: pick, secondary: null };
        };

        const onKeyDown = (ev) => {
            if (ev.key === 'Escape') {
                ev.preventDefault();
                ev.stopImmediatePropagation();
                state.result = { status: 'cancelled' };
            }
        };

        document.addEventListener('mousemove', onMouseMove, true);
        document.addEventListener('click', onClick, true);
        document.addEventListener('keydown', onKeyDown, true);

        window.__siuaPickers[token] = {
            getState: () => state,
            setKind: (k) => {
                state.kind = k || 'auto';
                state.step = 1;
                state.optionPick = null;
                state.finishRequested = false;
                refreshHudText();
            },
            notifyChildOptionPicked: () => {
                state.kind = 'quiz';
                state.step = 2;
                refreshHudText();
            },
            takeFinishRequest: () => {
                const req = !!state.finishRequested;
                state.finishRequested = false;
                return req;
            },
            cleanup: () => {
                document.removeEventListener('mousemove', onMouseMove, true);
                document.removeEventListener('click', onClick, true);
                document.removeEventListener('keydown', onKeyDown, true);
                try { hoverCtrlBox.remove(); } catch {}
                try { hoverContainerBox.remove(); } catch {}
                try { if (hudBar) hudBar.remove(); } catch {}
                delete window.__siuaPickers[token];
            }
        };
        return true;
        """);

    public static async Task<IReadOnlyList<DetectedOverlayCandidate>> ScanVisibleOverlaysAsync(
        IPage page,
        string platform,
        CancellationToken cancellationToken = default)
    {
        if (page.IsClosed)
            return [];

        var allCandidates = new List<DetectedOverlayCandidate>();
        foreach (var frame in GetActiveFrames(page))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var jsonElement = await frame.EvaluateAsync<JsonElement>(ScanFrameScript, new { })
                    .WaitAsync(cancellationToken);
                if (jsonElement.ValueKind != JsonValueKind.Array)
                    continue;

                var isMain = ReferenceEquals(frame, page.MainFrame);
                foreach (var item in jsonElement.EnumerateArray())
                {
                    var candidate = ParseCandidate(item, frame.Url, isMain);
                    if (candidate is not null && !candidate.IsProtected)
                        allCandidates.Add(candidate);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // 跨域或瞬态导航 frame 跳过
            }
        }

        return allCandidates
            .OrderByDescending(c => c.IsHitAtCenter)
            .ThenByDescending(c => c.ZIndex)
            .ThenByDescending(c => c.Actions.Count)
            .ToArray();
    }

    public static OverlayRule? BuildRuleFromCandidate(
        DetectedOverlayCandidate candidate,
        string platform,
        OverlayRuleSource source,
        DetectedOverlayAction? chosenAction = null,
        string? preferredName = null)
    {
        if (candidate.IsProtected || string.IsNullOrWhiteSpace(candidate.ContainerSelector))
            return null;

        var targetPlatform = string.IsNullOrWhiteSpace(platform) ? OverlayPlatforms.All : platform.Trim();
        var ruleName = string.IsNullOrWhiteSpace(preferredName) ? candidate.Title : preferredName.Trim();

        if (chosenAction is null && !string.IsNullOrWhiteSpace(candidate.OuterHtml))
        {
            var parsed = OverlayHtmlParser.TryParseSnippet(
                candidate.OuterHtml,
                ruleName,
                targetPlatform,
                candidate.IsQuizLike ? OverlayRuleKind.Quiz : null,
                source);
            if (parsed.Success && parsed.Rule is not null)
            {
                if (string.IsNullOrWhiteSpace(parsed.Rule.ContainerSelector))
                    parsed.Rule.ContainerSelector = candidate.ContainerSelector;
                return parsed.Rule;
            }
        }

        if (candidate.IsQuizLike && !string.IsNullOrWhiteSpace(candidate.OuterHtml))
        {
            var parsedQuiz = OverlayHtmlParser.TryParseSnippet(
                candidate.OuterHtml,
                ruleName,
                targetPlatform,
                OverlayRuleKind.Quiz,
                source);
            if (parsedQuiz.Success && parsedQuiz.Rule is not null)
            {
                if (chosenAction is not null)
                {
                    if (chosenAction.IsSubmitLike && string.IsNullOrWhiteSpace(parsedQuiz.Rule.SubmitSelector))
                    {
                        parsedQuiz.Rule.SubmitSelector = chosenAction.Selector;
                    }
                    else
                    {
                        parsedQuiz.Rule.CloseSelector = chosenAction.Selector;
                        parsedQuiz.Rule.CloseButtonText = chosenAction.NeedsTextFallback ? chosenAction.Text : string.Empty;
                    }
                }
                return parsedQuiz.Rule;
            }
        }

        var action = chosenAction ?? candidate.Actions.FirstOrDefault();
        if (action is null || string.IsNullOrWhiteSpace(action.Selector))
            return null;

        return new OverlayRule
        {
            Name = string.IsNullOrWhiteSpace(ruleName) ? $"遮罩 ({candidate.ContainerSelector})" : ruleName,
            Platform = targetPlatform,
            Kind = OverlayRuleKind.Close,
            ContainerSelector = candidate.ContainerSelector,
            CloseSelector = action.Selector,
            CloseButtonText = action.NeedsTextFallback ? action.Text : string.Empty,
            IsEnabled = true,
            Source = source,
            SampleSnippet = CompactSnippet(candidate.OuterHtml)
        };
    }

    public static async Task<ManualOverlayRecordingHandle?> StartManualCloseRecordingAsync(
        IElementHandle containerElement,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var frame = await containerElement.OwnerFrameAsync();
            if (frame is null || frame.IsDetached)
                return null;

            var token = Guid.NewGuid().ToString("N");
            var info = await containerElement.EvaluateAsync<JsonElement>(StartRecordScript, token)
                .WaitAsync(cancellationToken);

            if (info.ValueKind != JsonValueKind.Object)
                return null;

            var containerSelector = GetString(info, "containerSelector");
            if (string.IsNullOrWhiteSpace(containerSelector))
                return null;

            return new ManualOverlayRecordingHandle(
                frame,
                token,
                containerSelector,
                GetString(info, "title"),
                GetString(info, "outerHtml"),
                GetBool(info, "isProtected"));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    public static async Task<OverlayRule?> CompleteManualCloseRecordingAsync(
        ManualOverlayRecordingHandle? handle,
        string platform,
        CancellationToken cancellationToken = default)
    {
        if (handle is null)
            return null;

        JsonElement clicksJson;
        try
        {
            if (handle.Frame.IsDetached)
                return null;

            clicksJson = await handle.Frame.EvaluateAsync<JsonElement>(FinishRecordScript, handle.Token)
                .WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }

        if (handle.IsProtected || clicksJson.ValueKind != JsonValueKind.Array)
            return null;

        var clicks = new List<RecordedClick>();
        foreach (var item in clicksJson.EnumerateArray())
        {
            var selector = GetString(item, "selector");
            if (string.IsNullOrWhiteSpace(selector))
                continue;

            var click = new RecordedClick(
                selector,
                GetString(item, "text"),
                GetString(item, "ariaLabel"),
                GetBool(item, "needsTextFallback"),
                GetBool(item, "isOptionLike"),
                GetBool(item, "isSubmitLike"),
                GetBool(item, "isCloseLike"),
                GetBool(item, "isRisky"));

            if (click.IsRisky)
                return null;

            clicks.Add(click);
        }

        if (clicks.Count == 0)
            return null;

        var targetPlatform = string.IsNullOrWhiteSpace(platform) ? OverlayPlatforms.All : platform.Trim();
        var baseName = string.IsNullOrWhiteSpace(handle.Title)
            ? $"录制规则 ({handle.ContainerSelector})"
            : handle.Title;

        var optionClick = clicks.FirstOrDefault(c => c.IsOptionLike);
        var finalClick = clicks.Last();
        var hasQuizSequence = optionClick is not null && clicks.Count >= 2 &&
                              (!string.Equals(optionClick.Selector, finalClick.Selector, StringComparison.Ordinal) ||
                               finalClick.IsSubmitLike || finalClick.IsCloseLike);

        if (hasQuizSequence)
        {
            OverlayRule? parsedQuiz = null;
            if (!string.IsNullOrWhiteSpace(handle.OuterHtml))
            {
                var res = OverlayHtmlParser.TryParseSnippet(
                    handle.OuterHtml,
                    baseName,
                    targetPlatform,
                    OverlayRuleKind.Quiz,
                    OverlayRuleSource.ManualRecorded);
                if (res.Success)
                    parsedQuiz = res.Rule;
            }

            var submitClick = clicks.LastOrDefault(c => c.IsSubmitLike && !c.IsOptionLike);
            var closeClick = clicks.LastOrDefault(c => !c.IsOptionLike && (c.IsCloseLike || !c.IsSubmitLike));

            return new OverlayRule
            {
                Name = parsedQuiz?.Name ?? baseName,
                Platform = targetPlatform,
                Kind = OverlayRuleKind.Quiz,
                ContainerSelector = string.IsNullOrWhiteSpace(parsedQuiz?.ContainerSelector)
                    ? handle.ContainerSelector
                    : parsedQuiz.ContainerSelector,
                QuestionSelector = parsedQuiz?.QuestionSelector ?? string.Empty,
                OptionSelector = string.IsNullOrWhiteSpace(parsedQuiz?.OptionSelector)
                    ? optionClick!.Selector
                    : parsedQuiz.OptionSelector,
                SubmitSelector = submitClick?.Selector ?? parsedQuiz?.SubmitSelector ?? string.Empty,
                CloseSelector = closeClick?.Selector ?? parsedQuiz?.CloseSelector ?? string.Empty,
                CloseButtonText = closeClick is { NeedsTextFallback: true }
                    ? closeClick.Text
                    : parsedQuiz?.CloseButtonText ?? string.Empty,
                MatchKeywords = parsedQuiz?.MatchKeywords ?? string.Empty,
                IsEnabled = true,
                Source = OverlayRuleSource.ManualRecorded,
                SampleSnippet = CompactSnippet(handle.OuterHtml)
            };
        }

        var chosen = clicks.LastOrDefault(c => c.IsCloseLike) ?? finalClick;
        return new OverlayRule
        {
            Name = baseName,
            Platform = targetPlatform,
            Kind = OverlayRuleKind.Close,
            ContainerSelector = handle.ContainerSelector,
            CloseSelector = chosen.Selector,
            CloseButtonText = chosen.NeedsTextFallback ? chosen.Text : string.Empty,
            IsEnabled = true,
            Source = OverlayRuleSource.ManualRecorded,
            SampleSnippet = CompactSnippet(handle.OuterHtml)
        };
    }

    public static async Task<PickerSelectionResult> PickOverlayInBrowserAsync(
        IPage page,
        string platform,
        OverlayRuleKind? forcedKind,
        string? preferredName,
        CancellationToken cancellationToken = default)
    {
        if (page.IsClosed)
            return new PickerSelectionResult(false, "目标浏览器页面已关闭，请重新选择运行中的页面", null, null);

        try
        {
            await page.BringToFrontAsync().WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
        }

        var token = Guid.NewGuid().ToString("N");
        var initialKind = forcedKind switch
        {
            OverlayRuleKind.Quiz => "quiz",
            OverlayRuleKind.Close => "close",
            _ => "auto"
        };

        var injectedFrames = new List<IFrame>();
        try
        {
            foreach (var frame in GetActiveFrames(page))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    await frame.EvaluateAsync(
                        InstallPickerScript,
                        new { token, isMain = ReferenceEquals(frame, page.MainFrame), initialKind })
                        .WaitAsync(cancellationToken);
                    injectedFrames.Add(frame);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                }
            }

            if (injectedFrames.Count == 0)
                return new PickerSelectionResult(false, "未能在目标页面中启动点击拾取模式", null, null);

            var lastSyncedKind = initialKind;
            JsonElement? pendingPrimaryPick = null;

            while (!page.IsClosed)
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var frame in injectedFrames.ToArray())
                {
                    if (frame.IsDetached)
                        continue;

                    try
                    {
                        var stateJson = await frame.EvaluateAsync<JsonElement>(
                                "(t) => window.__siuaPickers && window.__siuaPickers[t] ? window.__siuaPickers[t].getState() : null",
                                token)
                            .WaitAsync(cancellationToken);
                        if (stateJson.ValueKind != JsonValueKind.Object)
                            continue;

                        if (ReferenceEquals(frame, page.MainFrame))
                        {
                            var currentKind = GetString(stateJson, "kind");
                            if (!string.IsNullOrWhiteSpace(currentKind) &&
                                !string.Equals(currentKind, lastSyncedKind, StringComparison.Ordinal))
                            {
                                lastSyncedKind = currentKind;
                                pendingPrimaryPick = null;
                                foreach (var other in injectedFrames)
                                {
                                    if (ReferenceEquals(other, page.MainFrame) || other.IsDetached)
                                        continue;
                                    try
                                    {
                                        await other.EvaluateAsync(
                                            "(arg) => { if (window.__siuaPickers && window.__siuaPickers[arg.t]) window.__siuaPickers[arg.t].setKind(arg.k); }",
                                            new { t = token, k = currentKind }).WaitAsync(cancellationToken);
                                    }
                                    catch
                                    {
                                    }
                                }
                            }

                            var finishRequested = await frame.EvaluateAsync<bool>(
                                "(t) => window.__siuaPickers && window.__siuaPickers[t] ? window.__siuaPickers[t].takeFinishRequest() : false",
                                token).WaitAsync(cancellationToken);
                            if (finishRequested && pendingPrimaryPick is { } primaryOnly)
                            {
                                var rule = BuildRuleFromPickerPicks("quiz", primaryOnly, null, platform, preferredName);
                                if (rule is null)
                                    return new PickerSelectionResult(false, "未能根据点击元素生成有效的遮罩规则", null, null);
                                return new PickerSelectionResult(false, null, rule, rule.SelectorSummary);
                            }
                        }
                        else
                        {
                            var childStep = stateJson.TryGetProperty("step", out var stepEl) && stepEl.ValueKind == JsonValueKind.Number
                                ? stepEl.GetInt32()
                                : 1;
                            if (childStep == 2 &&
                                pendingPrimaryPick is null &&
                                stateJson.TryGetProperty("optionPick", out var childOptEl) &&
                                childOptEl.ValueKind == JsonValueKind.Object)
                            {
                                pendingPrimaryPick = childOptEl.Clone();
                                lastSyncedKind = "quiz";
                                try
                                {
                                    await page.MainFrame.EvaluateAsync(
                                        "(t) => { if (window.__siuaPickers && window.__siuaPickers[t]) window.__siuaPickers[t].notifyChildOptionPicked(); }",
                                        token).WaitAsync(cancellationToken);
                                }
                                catch
                                {
                                }
                            }
                        }

                        if (!stateJson.TryGetProperty("result", out var resultEl) ||
                            resultEl.ValueKind != JsonValueKind.Object)
                            continue;

                        var status = GetString(resultEl, "status");
                        if (status == "cancelled")
                            return new PickerSelectionResult(true, null, null, "已取消浏览器内点击拾取");

                        if (status == "error")
                            return new PickerSelectionResult(false, GetString(resultEl, "message"), null, null);

                        if (status == "done")
                        {
                            var kindStr = GetString(resultEl, "kind");
                            var primaryEl = resultEl.TryGetProperty("primary", out var pEl) && pEl.ValueKind == JsonValueKind.Object
                                ? pEl
                                : (pendingPrimaryPick ?? default);
                            var secondaryEl = resultEl.TryGetProperty("secondary", out var sEl) && sEl.ValueKind == JsonValueKind.Object
                                ? sEl
                                : (JsonElement?)null;

                            if (primaryEl.ValueKind != JsonValueKind.Object)
                                return new PickerSelectionResult(false, "未能根据点击元素生成有效的遮罩规则", null, null);

                            var rule = BuildRuleFromPickerPicks(kindStr, primaryEl, secondaryEl, platform, preferredName);
                            if (rule is null)
                                return new PickerSelectionResult(false, "未能根据点击元素生成有效的遮罩规则", null, null);

                            return new PickerSelectionResult(false, null, rule, rule.SelectorSummary);
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch
                    {
                    }
                }

                await Task.Delay(120, cancellationToken);
            }

            return new PickerSelectionResult(true, "页面已关闭，拾取已结束", null, null);
        }
        catch (OperationCanceledException)
        {
            return new PickerSelectionResult(true, null, null, "已取消浏览器内点击拾取");
        }
        finally
        {
            foreach (var frame in injectedFrames)
            {
                if (frame.IsDetached)
                    continue;
                try
                {
                    await frame.EvaluateAsync(
                        "(t) => { if (window.__siuaPickers && window.__siuaPickers[t]) window.__siuaPickers[t].cleanup(); }",
                        token);
                }
                catch
                {
                }
            }
        }
    }

    private static OverlayRule? BuildRuleFromPickerPicks(
        string kindStr,
        JsonElement primaryEl,
        JsonElement? secondaryEl,
        string platform,
        string? preferredName)
    {
        if (primaryEl.ValueKind != JsonValueKind.Object)
            return null;

        var containerSelector = GetString(primaryEl, "containerSelector");
        if (string.IsNullOrWhiteSpace(containerSelector) || GetBool(primaryEl, "isProtected"))
            return null;

        var targetPlatform = string.IsNullOrWhiteSpace(platform) ? OverlayPlatforms.All : platform.Trim();
        var title = GetString(primaryEl, "title");
        var outerHtml = GetString(primaryEl, "outerHtml");
        var ruleName = string.IsNullOrWhiteSpace(preferredName)
            ? (string.IsNullOrWhiteSpace(title) ? $"拾取遮罩 ({containerSelector})" : title)
            : preferredName.Trim();

        if (kindStr == "quiz")
        {
            OverlayRule? parsedQuiz = null;
            if (!string.IsNullOrWhiteSpace(outerHtml))
            {
                var parsed = OverlayHtmlParser.TryParseSnippet(
                    outerHtml,
                    ruleName,
                    targetPlatform,
                    OverlayRuleKind.Quiz,
                    OverlayRuleSource.BrowserPicked);
                if (parsed.Success)
                    parsedQuiz = parsed.Rule;
            }

            var optSelector = GetString(primaryEl, "controlSelector");
            var submitSelector = parsedQuiz?.SubmitSelector ?? string.Empty;
            var closeSelector = parsedQuiz?.CloseSelector ?? string.Empty;
            var closeText = parsedQuiz?.CloseButtonText ?? string.Empty;

            if (secondaryEl is { ValueKind: JsonValueKind.Object } secEl)
            {
                var secSel = GetString(secEl, "controlSelector");
                var secText = GetString(secEl, "controlText");
                var secNeedsText = GetBool(secEl, "needsTextFallback");
                var secIsSubmit = GetBool(secEl, "isSubmitLike");
                if (!string.IsNullOrWhiteSpace(secSel))
                {
                    if (secIsSubmit)
                    {
                        submitSelector = secSel;
                    }
                    else
                    {
                        closeSelector = secSel;
                        closeText = secNeedsText ? secText : string.Empty;
                    }
                }
            }

            return new OverlayRule
            {
                Name = ruleName,
                Platform = targetPlatform,
                Kind = OverlayRuleKind.Quiz,
                ContainerSelector = containerSelector,
                QuestionSelector = parsedQuiz?.QuestionSelector ?? string.Empty,
                OptionSelector = string.IsNullOrWhiteSpace(optSelector) ? (parsedQuiz?.OptionSelector ?? string.Empty) : optSelector,
                SubmitSelector = submitSelector,
                CloseSelector = closeSelector,
                CloseButtonText = closeText,
                MatchKeywords = parsedQuiz?.MatchKeywords ?? string.Empty,
                IsEnabled = true,
                Source = OverlayRuleSource.BrowserPicked,
                SampleSnippet = CompactSnippet(outerHtml)
            };
        }

        var controlSelector = GetString(primaryEl, "controlSelector");
        if (string.IsNullOrWhiteSpace(controlSelector))
            return null;

        var needsText = GetBool(primaryEl, "needsTextFallback");
        var controlText = GetString(primaryEl, "controlText");
        return new OverlayRule
        {
            Name = ruleName,
            Platform = targetPlatform,
            Kind = OverlayRuleKind.Close,
            ContainerSelector = containerSelector,
            CloseSelector = controlSelector,
            CloseButtonText = needsText ? controlText : string.Empty,
            IsEnabled = true,
            Source = OverlayRuleSource.BrowserPicked,
            SampleSnippet = CompactSnippet(outerHtml)
        };
    }

    private static IEnumerable<IFrame> GetActiveFrames(IPage page)
    {
        yield return page.MainFrame;
        foreach (var frame in page.Frames)
        {
            if (ReferenceEquals(frame, page.MainFrame) || frame.IsDetached)
                continue;
            yield return frame;
        }
    }

    private static DetectedOverlayCandidate? ParseCandidate(JsonElement item, string frameUrl, bool isMainFrame)
    {
        if (item.ValueKind != JsonValueKind.Object)
            return null;

        var containerSelector = GetString(item, "containerSelector");
        if (string.IsNullOrWhiteSpace(containerSelector))
            return null;

        var actions = new List<DetectedOverlayAction>();
        if (item.TryGetProperty("actions", out var actionsEl) && actionsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var actionEl in actionsEl.EnumerateArray())
            {
                var selector = GetString(actionEl, "selector");
                if (string.IsNullOrWhiteSpace(selector))
                    continue;
                actions.Add(new DetectedOverlayAction(
                    selector,
                    GetString(actionEl, "text"),
                    GetString(actionEl, "ariaLabel"),
                    GetBool(actionEl, "needsTextFallback"),
                    GetBool(actionEl, "isSubmitLike"),
                    GetBool(actionEl, "isCloseLike")));
            }
        }

        return new DetectedOverlayCandidate(
            frameUrl,
            isMainFrame,
            containerSelector,
            GetString(item, "title"),
            GetString(item, "previewText"),
            GetString(item, "outerHtml"),
            GetBool(item, "isHitAtCenter"),
            GetDouble(item, "zIndex"),
            GetDouble(item, "areaRatio"),
            GetBool(item, "isQuizLike"),
            GetBool(item, "isProtected"),
            actions);
    }

    private static string CompactSnippet(string? outerHtml)
    {
        if (string.IsNullOrWhiteSpace(outerHtml))
            return string.Empty;
        var single = string.Join(' ', outerHtml.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return single.Length <= 260 ? single : single[..257] + "...";
    }

    private static string GetString(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var val) && val.ValueKind == JsonValueKind.String
            ? val.GetString() ?? string.Empty
            : string.Empty;

    private static bool GetBool(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var val) && val.ValueKind is JsonValueKind.True or JsonValueKind.False && val.GetBoolean();

    private static double GetDouble(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var val) && val.ValueKind == JsonValueKind.Number && val.TryGetDouble(out var num)
            ? num
            : 0;

    private sealed record RecordedClick(
        string Selector,
        string Text,
        string AriaLabel,
        bool NeedsTextFallback,
        bool IsOptionLike,
        bool IsSubmitLike,
        bool IsCloseLike,
        bool IsRisky);
}
