using System.Text.Json;
using TiebaAssistant.Core;

namespace TiebaAssistant.App;

public sealed partial class BrowserService
{
    public Task<bool> BrowseRepliesAsync(string url, string profile, bool newest, CancellationToken token) =>
        ActAsync("", "if(location.origin+location.pathname!==" + JsonSerializer.Serialize(url) + ")return false;" +
            (newest ? """
            const tabs=all('.sub-tab-container .sub-tab-item').filter(e=>text(e)==='倒序');
            if(tabs.length!==1)return false;
            tabs[0].click();
            return true;
            """ : """
            const last=all('.pb-comment-item').at(-1);
            if(!last)return false;
            last.scrollIntoView({block:'end'});
            return true;
            """), token, profile);

    public async Task<bool> ClickReplyAsync(string display, Post post, CancellationToken token, string? profile = null)
    {
        if (profile == null) return post.Route?.ParentId == null && await ClickLegacyAsync(display, post, token);
        if (string.IsNullOrWhiteSpace(post.Forum)) return false;
        var check = "const target=" + JsonSerializer.Serialize(new
        {
            post.Url, post.Title, post.Forum, Parent = post.Route?.ParentId, Matches = post.Route?.Matches, Draft = post.Draft.Trim().ReplaceLineEndings("\n")
        }) + ";" + """
            if(location.origin+location.pathname!==target.Url || !target.Draft) return false;
            const headings=all('.center-content .image-text .pc-pb-title .pb-title');
            const forums=all('.enter-forum-wrapper a.forum-info-left');
            if(headings.length!==1 || text(headings[0])!==target.Title || forums.length!==1 ||
               forums[0].origin!==location.origin || forums[0].pathname!=='/f' ||
               new URL(forums[0].href).searchParams.get('kw')?.toLowerCase()!==target.Forum.toLowerCase())return false;
            const scoped=(e,s)=>[...e.querySelectorAll(s)].filter(shown);
            const mine=e=>{
              const a=scoped(e,':scope > .head-line a.name-info-link');
              return a.length===1 && a[0].origin===location.origin && a[0].pathname==='/home/main' &&
                 new URL(a[0].href).searchParams.get('id')===expectedProfile;
            };
            const floors=all('.pb-comment-item');
            const parents=floors.filter(e=>e.dataset.id===target.Parent);
            if(target.Parent && (parents.length!==1 || !mine(parents[0])))return false;
            const parent=target.Parent && parents[0];
            const replies=parent?scoped(parent,'.lzl-wrapper .pb-lzl-item'):floors;
            if(target.Matches!=null && replies.filter(e=>mine(e) &&
              text(e.querySelector(':scope > .comment-content > .pb-rich-text'))===target.Draft).length!==target.Matches)return false;
            if(!parent && floors.some(mine))return false;
            const roots=parent?scoped(parent,':scope > .comment-content > .pc-pb-reply-box'):
                all('.center-content .image-text .pc-pb-reply-box').filter(e=>!e.closest('.pb-comment-item'));
            if(roots.length!==1 && !(parent && !roots.length))return false;
            const inside=s=>roots.length?scoped(roots[0],s):[];
            const editors=inside('.pc-focus-reply-box .post-editor-content .ql-editor[contenteditable=true]');
            const buttons=inside('.pc-focus-reply-box .actions .publish-btn').filter(e=>text(e)==='发布');
            """;
        Task<bool> Run(string action) => ActAsync(display, check + action, token, profile);
        if (!await Run("""
            if(parent){
              const triggers=scoped(parent,':scope > .comment-content > .pc-pb-comments-desc .reply-container');
              if(triggers.length!==1 || editors.length || triggers[0].closest('[disabled],[aria-disabled=true],.disabled') ||
                 getComputedStyle(triggers[0]).pointerEvents==='none')return false;
              triggers[0].click();
              return true;
            }
            const boxes=inside('.reply-input .box');
            if(boxes.length!==1 || editors.length || boxes[0].closest('[disabled],[aria-disabled=true],.disabled'))return false;
            boxes[0].click();
            return true;
            """)) return false;
        // 仅轮询可见控件，插入正文与发布均只执行一次。
        async Task<bool> Ready(string predicate)
        {
            for (int i = 0; i < 12; i++)
            {
                await Task.Delay(200, token);
                if (await Run(predicate)) return true;
            }
            return false;
        }
        if (!await Ready("return editors.length===1 && buttons.length===1;")) return false;

        if (!await Run("""
            if(editors.length!==1 || buttons.length!==1 || text(editors[0]) || !editors[0].classList.contains('ql-blank'))return false;
            editors[0].focus();
            if(document.activeElement!==editors[0])return false;
            return document.execCommand('insertText',false,target.Draft);
            """)) return false;
        const string enabled = """
            if(editors.length!==1 || buttons.length!==1 || text(editors[0])!==target.Draft ||
               buttons[0].closest('[disabled],[aria-disabled=true],.disabled,.button-wrapper-disabled') ||
               getComputedStyle(buttons[0]).pointerEvents==='none')return false;
            const button=buttons[0];
            """;
        if (!await Ready(enabled + "button.scrollIntoView({block:'center',behavior:'instant'});return true;"))
            return false;
        await Task.Delay(150, token);
        return await Run(enabled + """
            if(!parent){button.click();return true;}
            // 新版楼中楼发布控件有内层文字和外层容器，按实际命中位置触发一次完整点击。
            const rect=button.getBoundingClientRect();
            const x=rect.left+rect.width/2,y=rect.top+rect.height/2;
            const hit=document.elementFromPoint(x,y);
            if(!hit || !button.contains(hit) || hit.closest('[disabled],[aria-disabled=true],.disabled'))return false;
            const options={bubbles:true,cancelable:true,view:window,clientX:x,clientY:y,button:0,detail:1};
            hit.dispatchEvent(new MouseEvent('mousedown',{...options,buttons:1}));
            if(!hit.isConnected || !shown(button))return true;
            hit.dispatchEvent(new MouseEvent('mouseup',options));
            if(hit.isConnected && shown(button) && text(editors[0])===target.Draft &&
               !button.closest('[disabled],[aria-disabled=true],.disabled,.button-wrapper-disabled'))
                hit.dispatchEvent(new MouseEvent('click',options));
            return true;
            """);
    }

    private Task<bool> ClickLegacyAsync(string display, Post post, CancellationToken token) =>
        ActAsync(display, "const url=" + JsonSerializer.Serialize(post.Url) + ",draft=" +
            JsonSerializer.Serialize(post.Draft.ReplaceLineEndings("\n")) + ";" + """
            if(location.origin+location.pathname!==url) return false;
            const editors=all('#ueditor_replace[contenteditable=true],.poster_body [contenteditable=true]');
            const buttons=all('.poster_body .poster_submit,#tb_rich_poster_container .poster_submit')
               .filter(e=>['发表','发表回复'].includes(text(e)));
            if(editors.length!==1 || buttons.length!==1 || text(editors[0]) || buttons[0].disabled ||
               buttons[0].getAttribute('aria-disabled')==='true') return false;
            const editor=editors[0];
            editor.focus();
            editor.innerText=draft;
            editor.dispatchEvent(new InputEvent('input',{bubbles:true,inputType:'insertText',data:draft}));
            if(text(editor)!==draft || !buttons[0].isConnected || !shown(buttons[0]) ||
               location.origin+location.pathname!==url || all('[role=dialog],.dialog,.verify-wrap,.captcha').length) return false;
            buttons[0].click();
            return true;
            """, token);
}
