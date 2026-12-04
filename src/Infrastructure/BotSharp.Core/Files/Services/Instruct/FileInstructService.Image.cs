using BotSharp.Abstraction.Instructs;
using BotSharp.Abstraction.Instructs.Models;
using BotSharp.Abstraction.Instructs.Options;
using BotSharp.Abstraction.Models;
using BotSharp.Abstraction.Settings;
using System.IO;

namespace BotSharp.Core.Files.Services;

public partial class FileInstructService
{
    public async Task<string> ReadImages(string text, IEnumerable<InstructFileModel> images, InstructOptions? options = null)
    {
        var settingService = _services.GetRequiredService<ISettingService>();
        var innerAgentId = options?.AgentId ?? Guid.Empty.ToString();
        var instruction = await RenderAgentTemplate(innerAgentId, options?.TemplateName, options?.Data);
        text = RenderText(text, options?.Data);

        var llmConfig = await _services.GetRequiredService<IAgentService>()
            .ResolveLlmConfig(options?.AgentId, options?.TemplateName, options?.Provider, options?.Model);
        var completion = CompletionProvider.GetChatCompletion(_services, provider: llmConfig.Provider, model: llmConfig.Model, multiModal: true);
        var message = await completion.GetChatCompletions(new Agent()
        {
            Id = innerAgentId,
            Instruction = instruction,
            LlmConfig = llmConfig
        }, new List<RoleDialogModel>
        {
            new RoleDialogModel(AgentRole.User, text)
            {
                Files = images?.Select(x => new BotSharpFile
                {
                    FileUrl = x.FileUrl,
                    FileData = x.FileData,
                    ContentType = x.ContentType
                }).ToList() ?? []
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

    public async Task<RoleDialogModel> GenerateImage(string text, InstructOptions? options = null)
    {
        var innerAgentId = options?.AgentId ?? Guid.Empty.ToString();
        var instruction = await RenderAgentTemplate(innerAgentId, options?.TemplateName, options?.Data);
        text = RenderText(text, options?.Data);

        var textContent = text.IfNullOrEmptyAs(instruction).IfNullOrEmptyAs(string.Empty);
        var (provider, model) = GetImageProviderModel(options);
        var completion = CompletionProvider.GetImageCompletion(_services, provider: provider, model: model);
        var message = await completion.GetImageGeneration(new Agent()
        {
            Id = innerAgentId,
            Instruction = instruction
        }, new RoleDialogModel(AgentRole.User, textContent));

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

        return message;
    }

    public async Task<RoleDialogModel> VaryImage(InstructFileModel image, InstructOptions? options = null)
    {
        if (string.IsNullOrWhiteSpace(image?.FileUrl) && string.IsNullOrWhiteSpace(image?.FileData))
        {
            throw new ArgumentException($"Cannot find image url or data!");
        }

        var innerAgentId = options?.AgentId ?? Guid.Empty.ToString();
        var (provider, model) = GetImageProviderModel(options);
        var completion = CompletionProvider.GetImageCompletion(_services, provider: provider, model: model);
        var binary = await DownloadFile(image);

        // Convert image
        var converter = GetImageConverter(options?.ImageConverter);
        if (converter != null)
        {
            binary = await converter.ConvertImage(binary);
            image.FileExtension = "png";
        }

        using var stream = binary.ToStream();
        stream.Position = 0;

        var fileName = BuildFileName(image.FileName, image.FileExtension, "image", "png");
        var message = await completion.GetImageVariation(new Agent()
        {
            Id = innerAgentId
        }, new RoleDialogModel(AgentRole.User, string.Empty), stream, fileName);

        stream.Close();

        await HookEmitter.Emit<IInstructHook>(_services, async hook =>
            await hook.OnResponseGenerated(new InstructResponseModel
            {
                AgentId = innerAgentId,
                Provider = completion.Provider,
                Model = completion.Model,
                UserMessage = string.Empty,
                CompletionText = message.Content
            }), innerAgentId);

        return message;
    }

    public async Task<RoleDialogModel> EditImage(string text, InstructFileModel image, InstructOptions? options = null)
    {
        if (string.IsNullOrWhiteSpace(image?.FileUrl) && string.IsNullOrWhiteSpace(image?.FileData))
        {
            throw new ArgumentException($"Cannot find image url or data!");
        }

        var innerAgentId = options?.AgentId ?? Guid.Empty.ToString();
        var instruction = await RenderAgentTemplate(innerAgentId, options?.TemplateName, options?.Data);
        text = RenderText(text, options?.Data);

        var (provider, model) = GetImageProviderModel(options);
        var completion = CompletionProvider.GetImageCompletion(_services, provider: provider, model: model);
        var binary = await DownloadFile(image);

        // Convert image
        var converter = GetImageConverter(options?.ImageConverter);
        if (converter != null)
        {
            binary = await converter.ConvertImage(binary);
            image.FileExtension = "png";
        }

        using var stream = binary.ToStream();
        stream.Position = 0;

        var fileName = BuildFileName(image.FileName,image.FileExtension, "image", "png");
        var textContent = text.IfNullOrEmptyAs(instruction).IfNullOrEmptyAs(string.Empty);
        var message = await completion.GetImageEdits(new Agent()
        {
            Id = innerAgentId
        }, new RoleDialogModel(AgentRole.User, textContent), stream, fileName);

        stream.Close();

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

        return message;
    }

    public async Task<RoleDialogModel> EditImage(string text, InstructFileModel image, InstructFileModel mask, InstructOptions? options = null)
    {
        if ((string.IsNullOrWhiteSpace(image?.FileUrl) && string.IsNullOrWhiteSpace(image?.FileData)) ||
            (string.IsNullOrWhiteSpace(mask?.FileUrl) && string.IsNullOrWhiteSpace(mask?.FileData)))
        {
            throw new ArgumentException($"Cannot find image/mask url or data");
        }

        var innerAgentId = options?.AgentId ?? Guid.Empty.ToString();
        var instruction = await RenderAgentTemplate(innerAgentId, options?.TemplateName, options?.Data);
        text = RenderText(text, options?.Data);

        var (provider, model) = GetImageProviderModel(options);
        var completion = CompletionProvider.GetImageCompletion(_services, provider: provider, model: model);
        var imageBinary = await DownloadFile(image);
        var maskBinary = await DownloadFile(mask);

        // Convert image
        var converter = GetImageConverter(options?.ImageConverter);
        if (converter != null)
        {
            imageBinary = await converter.ConvertImage(imageBinary);
            image.FileExtension = "png";

            maskBinary = await converter.ConvertImage(maskBinary);
            mask.FileExtension = "png";
        }

        using var imageStream = imageBinary.ToStream();
        imageStream.Position = 0;

        using var maskStream = maskBinary.ToStream();
        maskStream.Position = 0;

        var imageName = BuildFileName(image.FileName, image.FileExtension, "image", "png");
        var maskName = BuildFileName(mask.FileName, mask.FileExtension, "mask", "png");
        var textContent = text.IfNullOrEmptyAs(instruction).IfNullOrEmptyAs(string.Empty);
        var message = await completion.GetImageEdits(new Agent()
        {
            Id = innerAgentId
        }, new RoleDialogModel(AgentRole.User, textContent), imageStream, imageName, maskStream, maskName);

        imageStream.Close();
        maskStream.Close();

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

        return message;
    }

    public async Task<RoleDialogModel> ComposeImages(string text, InstructFileModel[] images, InstructOptions? options = null)
    {
        var innerAgentId = options?.AgentId ?? Guid.Empty.ToString();
        var instruction = await RenderAgentTemplate(innerAgentId, options?.TemplateName, options?.Data);
        text = RenderText(text, options?.Data);

        var (provider, model) = GetImageProviderModel(options);
        var completion = CompletionProvider.GetImageCompletion(_services, provider: provider, model: model);

        var streams = new List<Stream>();
        var fileNames = new List<string>();
        foreach (var image in images)
        {
            var binary = await DownloadFile(image);

            // Convert image
            var converter = GetImageConverter(options?.ImageConverter);
            if (converter != null)
            {
                binary = await converter.ConvertImage(binary);
                image.FileExtension = "png";
            }

            var stream = binary.ToStream();
            streams.Add(stream);

            var fileName = BuildFileName(image.FileName, image.FileExtension, "image", "png");
            fileNames.Add(fileName);
        }

        var textContent = text.IfNullOrEmptyAs(instruction).IfNullOrEmptyAs(string.Empty);
        var message = await completion.GetImageComposition(new Agent()
        {
            Id = innerAgentId
        }, new RoleDialogModel(AgentRole.User, textContent), streams.ToArray(), fileNames.ToArray());

        foreach (var stream in streams)
        {
            stream.Close();
        }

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

        return message;
    }

    private static (string Provider, string Model) GetImageProviderModel(InstructOptions? options)
    {
        if (string.IsNullOrEmpty(options?.Provider) || string.IsNullOrEmpty(options?.Model))
        {
            throw new InvalidOperationException("Image provider and model are required.");
        }

        return (options.Provider, options.Model);
    }
}
