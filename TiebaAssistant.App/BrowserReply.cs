using System.Text.Json;
using TiebaAssistant.Core;

namespace TiebaAssistant.App;

public sealed partial class BrowserService
{
    public async Task<bool> ClickReplyAsync(string display, Post post, CancellationToken token, string? profile = null)
    {
        if (profile == null) return await ClickLegacyAsync(display, post, token);
        if (string.IsNullOrWhiteSpace(post.Forum)) return false;
        var check = "const target=" + JsonSerializer.Serialize(new
        {
            post.Url, post.Title, post.Forum, Draft = post.Draft.Trim().ReplaceLineEndings("\n")
        }) + ";" + """
            if(location.origin+location.pathname!==target.Url || !target.Draft) return false;
            const headings=all('.center-content .image-text .pc-pb-title .pb-title');
            const forums=all('.enter-forum-wrapper a.forum-info-left');
            if(headings.length!==1 || text(headings[0])!==target.Title || forums.length!==1 ||
               forums[0].origin!==location.origin || forums[0].pathname!=='/f' ||
               new URL(forums[0].href).searchParams.get('kw')?.toLowerCase()!==target.Forum.toLowerCase())return false;
            const roots=all('.center-content .image-text .pc-pb-reply-box');
            if(roots.length!==1)return false;
            const inside=s=>[...roots[0].querySelectorAll(s)].filter(shown);
            const editors=inside('.pc-focus-reply-box .post-editor-content .ql-editor[contenteditable=true]');
            const buttons=inside('.pc-focus-reply-box .actions .publish-btn').filter(e=>text(e)==='发布');
            """;
        Task<bool> Run(string action) => ActAsync(display, check + action, token, profile);
        if (!await Run("""
            const boxes=inside('.reply-input .box');
            if(boxes.length!==1 || editors.length || boxes[0].closest('[disabled],[aria-disabled=true],.disabled'))return false;
            boxes[0].click();
            return true;
            """)) return false;
        await Task.Delay(500, token);
        if (!await Run("""
            if(editors.length!==1 || buttons.length!==1 || text(editors[0]) || !editors[0].classList.contains('ql-blank'))return false;
            editors[0].focus();
            if(document.activeElement!==editors[0])return false;
            return document.execCommand('insertText',false,target.Draft);
            """)) return false;
        await Task.Delay(350, token);
        return await Run("""
            if(editors.length!==1 || buttons.length!==1 || text(editors[0])!==target.Draft ||
               buttons[0].closest('[disabled],[aria-disabled=true],.disabled,.button-wrapper-disabled') ||
               getComputedStyle(buttons[0]).pointerEvents==='none')return false;
            buttons[0].click();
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
