using BotSharp.Abstraction.Files.Converters;
using BotSharp.Abstraction.Instructs;
using BotSharp.Abstraction.Instructs.Models;
using BotSharp.Abstraction.Instructs.Options;
using BotSharp.Abstraction.MLTasks;

namespace BotSharp.Core.Files.Services;

public partial class FileInstructService
{
    public async Task<string> ReadPdf(string text, List<InstructFileModel> files, InstructOptions? options = null)
    {
        var content = string.Empty;

        if (string.IsNullOrWhiteSpace(text) || files.IsNullOrEmpty())
        {
            return content;
        }

        var guid = Guid.NewGuid().ToString();
        var sessionDir = _fileStorage.BuildDirectory(SESSION_FOLDER, guid);
        DeleteIfExistDirectory(sessionDir, true);

        try
        {
            // Model fallback: request options -> template llm_config -> agent llmConfig -> global AgentSettings
            var agentSettings = _services.GetRequiredService<AgentSettings>();
            var agent = !string.IsNullOrEmpty(options?.AgentId)
                ? await _services.GetRequiredService<IAgentService>().GetAgent(options.AgentId)
                : null;
            var templateLlmConfig = agent?.Templates?.FirstOrDefault(x => x.Name.IsEqualTo(options?.TemplateName))?.LlmConfig;
            var llmConfig = templateLlmConfig?.IsValid == true ? new AgentLlmConfig(templateLlmConfig) : agent?.LlmConfig;
            var provider = options?.Provider ?? llmConfig?.Provider ?? agentSettings.LlmConfig.Provider;
            var model = options?.Model ?? llmConfig?.Model ?? agentSettings.LlmConfig.Model;

            var settingsService = _services.GetRequiredService<ILlmProviderService>();
            var modelSettings = settingsService.GetSetting(provider, model);
            var converter = GetImageConverter(options?.ImageConverter);
            
            if (converter == null && modelSettings?.AllowPdfReading != true)
            {
                var fileCoreSettings = _services.GetRequiredService<FileCoreSettings>();
                converter = GetImageConverter(fileCoreSettings?.ImageConverter?.Provider);
            }

            List<BotSharpFile> targetFiles;
            if (converter == null)
            {
                // Pass the pdf through as-is, so the provider reads the file data or fetches the url itself
                targetFiles = files.Select(x => new BotSharpFile
                {
                    FileUrl = x.FileUrl,
                    FileData = x.FileData,
                    ContentType = x.ContentType,
                    FileName = x.FileName.IfNullOrEmptyAs("file"),
                    FileExtension = x.FileExtension.IfNullOrEmptyAs("pdf")
                }).ToList();
            }
            else
            {
                // Only the image converter needs local pdf files
                var pdfFiles = await DownloadAndSaveFiles(sessionDir, files);
                var images = await ConvertPdfToImages(converter, pdfFiles);
                targetFiles = images.Select(x => new BotSharpFile { FileStorageUrl = x }).ToList();
            }

            if (targetFiles.IsNullOrEmpty())
            {
                return content;
            }

            var innerAgentId = options?.AgentId ?? Guid.Empty.ToString();
            var instruction = await RenderAgentTemplate(innerAgentId, options?.TemplateName, options?.Data);
            text = RenderText(text, options?.Data);

            var completion = CompletionProvider.GetChatCompletion(_services, provider: provider,
                model: model, multiModal: true);
            var message = await completion.GetChatCompletions(new Agent()
            {
                Id = innerAgentId,
                Instruction = instruction,
                LlmConfig = new AgentLlmConfig
                {
                    Provider = provider,
                    Model = model,
                    // The configured effort level belongs to the configured model, so skip it when the request overrides the model
                    ReasoningEffortLevel = model == llmConfig?.Model ? llmConfig?.ReasoningEffortLevel : null
                }
            }, new List<RoleDialogModel>
            {
                new RoleDialogModel(AgentRole.User, text)
                {
                    Files = targetFiles
                }
            });

            await HookEmitter.Emit<IInstructHook>(_services, async hook =>
                await hook.OnResponseGenerated(new InstructResponseModel
                {
                    AgentId = innerAgentId,
                    Provider = completion.Provider,
                    Model = completion.Model,
                    TemplateName = options?.TemplateName,
                    UserMessage = text,
                    SystemInstruction = instruction,
                    CompletionText = message.Content
                }), innerAgentId);

            return message.Content;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Error when analyzing pdf in file service.");
            return content;
        }
        finally
        {
            _fileStorage.DeleteDirectory(sessionDir);
        }
    }

    #region Private methods
    private async Task<IEnumerable<string>> DownloadAndSaveFiles(string dir, List<InstructFileModel> files, string extension = "pdf")
    {
        if (string.IsNullOrWhiteSpace(dir) || files.IsNullOrEmpty())
        {
            return Enumerable.Empty<string>();
        }

        var downloadTasks = files.Select(x => DownloadFile(x));
        await Task.WhenAll(downloadTasks);

        var locs = new List<string>();
        for (int i = 0; i < files.Count; i++)
        {
            var binary = downloadTasks.ElementAt(i).Result;
            if (binary == null || binary.IsEmpty)
            {
                continue;
            }

            try
            {
                var guid = Guid.NewGuid().ToString();
                var fileDir = _fileStorage.BuildDirectory(dir, guid);
                DeleteIfExistDirectory(fileDir, createNew: true);

                var outputDir = _fileStorage.BuildDirectory(fileDir, $"{guid}.{extension}");
                _fileStorage.SaveFileBytesToPath(outputDir, binary);
                locs.Add(outputDir);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, $"Error when saving #{i + 1} {extension} file.");
                continue;
            }
        }
        return locs;
    }

    private async Task<IEnumerable<string>> ConvertPdfToImages(IImageConverter converter, IEnumerable<string> files)
    {
        var images = new List<string>();
        if (converter == null || files.IsNullOrEmpty())
        {
            return files;
        }

        foreach (var file in files)
        {
            try
            {
                var dir = _fileStorage.GetParentDir(file);
                var folder = _fileStorage.BuildDirectory(dir, "screenshots");
                var urls = await converter.ConvertPdfToImages(file, folder);
                images.AddRange(urls);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, $"Error when converting pdf file to images ({file}).");
                continue;
            }
        }
        return images;
    }
    #endregion
}
