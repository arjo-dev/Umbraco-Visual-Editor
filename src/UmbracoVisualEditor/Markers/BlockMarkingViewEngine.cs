using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewEngines;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Models.Blocks;
using Umbraco.Cms.Core.Models.PublishedContent;

namespace UmbracoVisualEditor.Markers;

/// <summary>
/// Wraps the site's view engines so that, in edit mode, any partial whose model is a block
/// (<see cref="IBlockReference"/>: Block List, Block Grid, Single Block items) is surrounded by
/// <c>&lt;!--uve:b:{id}--&gt;</c> ... <c>&lt;!--/uve:b:{id}--&gt;</c>. Keyed on the model, not the view name, so it works
/// whatever the site calls its block views.
/// </summary>
internal sealed class BlockMarkingViewEngine(IViewEngine inner, IHttpContextAccessor httpContextAccessor) : IViewEngine
{
    public ViewEngineResult FindView(ActionContext context, string viewName, bool isMainPage)
        => Wrap(inner.FindView(context, viewName, isMainPage), isMainPage);

    public ViewEngineResult GetView(string? executingFilePath, string viewPath, bool isMainPage)
        => Wrap(inner.GetView(executingFilePath, viewPath, isMainPage), isMainPage);

    private ViewEngineResult Wrap(ViewEngineResult result, bool isMainPage)
        => result.Success && !isMainPage
            ? ViewEngineResult.Found(result.ViewName, new BlockMarkingView(result.View, httpContextAccessor))
            : result;

    private sealed class BlockMarkingView(IView inner, IHttpContextAccessor httpContextAccessor) : IView
    {
        // Block items expose their element as "Content". Typed items (BlockListItem<RichTextRow>) redeclare it with
        // "new", so there are several Content properties on the type; any of them returns the same element. Only used for
        // display labels, so a failure here must never break rendering.
        private static Guid? BlockContentTypeKey(IBlockReference block)
        {
            try
            {
                return block.GetType().GetProperties()
                    .Where(p => p.Name == "Content" && typeof(IPublishedElement).IsAssignableFrom(p.PropertyType))
                    .Select(p => p.GetValue(block) as IPublishedElement)
                    .FirstOrDefault(e => e is not null)?.ContentType.Key;
            }
            catch
            {
                return null;
            }
        }

        public string Path => inner.Path;

        /// <summary>
        /// The block a view renders, from its model: the block itself (<see cref="IBlockReference"/>), or its content
        /// element, which many sites pass to a block's partial instead (<c>block.Content</c>, often a ModelsBuilder
        /// model; #38). An element only counts when it's a block's content in the edited document (it has a placement
        /// there): not its settings, another page's blocks or a document. A list's own view (its model the
        /// <c>BlockListModel</c> or <c>BlockGridModel</c>) is none: its items are.
        /// </summary>
        private static (Guid ContentKey, Guid? ContentTypeKey)? BlockOf(object? model, EditModeRequest editMode)
            => model switch
            {
                IBlockReference block when editMode.BlockKeys.Contains(block.ContentKey)
                    => (block.ContentKey, BlockContentTypeKey(block)),
                IPublishedElement element and not IPublishedContent when HasPlacement(editMode, element.Key)
                    => (element.Key, element.ContentType.Key),
                _ => null,
            };

        // Placements are read from the session's values; if that fails, the page still renders (unmarked there).
        private static bool HasPlacement(EditModeRequest editMode, Guid key)
        {
            try
            {
                return editMode.BlockPlacements.ContainsKey(key);
            }
            catch
            {
                return false;
            }
        }

        public async Task RenderAsync(ViewContext context)
        {
            EditModeRequest? editMode = EditModeRequest.Get(httpContextAccessor.HttpContext);
            if (editMode is null || BlockOf(context.ViewData.Model, editMode) is not { } block)
            {
                await inner.RenderAsync(context);
                return;
            }

            // Same block key => same id, so nested partials for one block (e.g. a wrapper partial and the component
            // partial it passes the block on to, or a block's partial and the element partial inside it) share it.
            // Only the outermost writes the markers; the inner ones would just repeat them.
            var id = editMode.Markers.Register(
                MarkerKind.Block,
                block.ContentKey,
                ownerIsBlock: true,
                contentTypeKey: block.ContentTypeKey);
            if (!editMode.Markers.TryOpenBlock(id))
            {
                await inner.RenderAsync(context);
                return;
            }

            try
            {
                await context.Writer.WriteAsync($"<!--uve:b:{id}-->");
                await inner.RenderAsync(context);
                await context.Writer.WriteAsync($"<!--/uve:b:{id}-->");
            }
            finally
            {
                editMode.Markers.CloseBlock(id);
            }
        }
    }
}

internal sealed class BlockMarkingViewOptionsSetup(IHttpContextAccessor httpContextAccessor) : IPostConfigureOptions<MvcViewOptions>
{
    public void PostConfigure(string? name, MvcViewOptions options)
    {
        for (var i = 0; i < options.ViewEngines.Count; i++)
        {
            if (options.ViewEngines[i] is not BlockMarkingViewEngine)
            {
                options.ViewEngines[i] = new BlockMarkingViewEngine(options.ViewEngines[i], httpContextAccessor);
            }
        }
    }
}
