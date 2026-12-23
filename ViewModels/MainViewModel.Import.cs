using System.Collections.Generic;
using System.Threading.Tasks;
using SmartPhoto.Core.Import;

namespace SmartPhoto.ViewModels;

/// <summary>从手机导入用到的图库数据（导入页的 <see cref="ImportViewModel"/> 通过这里读写）。</summary>
public sealed partial class MainViewModel
{
    /// <summary>去重用：全部导入记录 + 图库里的 (文件名, 大小)。</summary>
    public async Task<ImportDedupe> CreateImportDedupeAsync(string deviceId)
    {
        var library = Timeline;
        var history = await Task.Run(_library.Database.GetImportHistory);
        return await Task.Run(() => new ImportDedupe(deviceId, history, ImportDedupe.LibraryFiles(library)));
    }

    /// <summary>写导入记录（ImportRunner 每成功一项调一次，后台线程）。</summary>
    public void AddImportRecords(IReadOnlyList<ImportRecord> records) => _library.Database.AddImportRecords(records);

    public int CountImportHistory() => _library.Database.CountImportHistory();

    public Task ClearImportHistoryAsync() => Task.Run(_library.Database.ClearImportHistory);
}
