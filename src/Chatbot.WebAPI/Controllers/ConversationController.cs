namespace Chatbot.WebAPI.Controllers;

using Chatbot.Application.UseCases.CreateConversation;
using Chatbot.Application.UseCases.GetConversation;
using Chatbot.Application.UseCases.ProcessMessage;
using Microsoft.AspNetCore.Mvc;

[ApiController]
[Route("api/conversations")]
public class ConversationController : ControllerBase
{
    private readonly CreateConversationUseCase _createConversation;
    private readonly GetConversationUseCase _getConversation;
    private readonly ProcessMessageUseCase _processMessage;

    public ConversationController(
        CreateConversationUseCase createConversation,
        GetConversationUseCase getConversation,
        ProcessMessageUseCase processMessage)
    {
        _createConversation = createConversation;
        _getConversation = getConversation;
        _processMessage = processMessage;
    }

    [HttpPost]
    public async Task<IActionResult> CreateConversation()
    {
        var result = await _createConversation.ExecuteAsync();
        return CreatedAtAction(nameof(GetConversation), new { conversationId = result.ConversationId }, result);
    }

    [HttpGet("{conversationId}")]
    public async Task<IActionResult> GetConversation(string conversationId)
    {
        try
        {
            var result = await _getConversation.ExecuteAsync(conversationId);
            return Ok(result);
        }
        catch (InvalidOperationException ex)
        {
            return NotFound(new { message = ex.Message });
        }
    }

    [HttpPost("{conversationId}/messages")]
    public async Task<IActionResult> ProcessMessage(string conversationId, [FromBody] ProcessMessageDto dto)
    {
        try
        {
            var request = new ProcessMessageRequest(conversationId, dto.Text);
            var result = await _processMessage.ReceiveAsync(request);
            return Accepted(result);
        }
        catch (InvalidOperationException ex)
        {
            return NotFound(new { message = ex.Message });
        }
    }
}

public record ProcessMessageDto(string Text);
