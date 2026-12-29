using System;
using System.Collections.Generic;
using DotNetCore.CAP.Messages;
using DotNetCore.CAP.Persistence;
using DotNetCore.CAP.Serialization;
using Microsoft.Extensions.Options;
using Xunit;

namespace DotNetCore.CAP.Test;

public class RetryMessageHelperTest
{
    private readonly ISerializer _serializer = new JsonUtf8Serializer(Options.Create(new CapOptions()));

    [Fact]
    public void TryDeserialize_ValidContent_ReturnsMessage()
    {
        var original = CreateMessage("1");
        var json = _serializer.Serialize(original);

        var success = RetryMessageHelper.TryDeserialize(_serializer, json, out var message, out var error);

        Assert.True(success);
        Assert.Null(error);
        Assert.NotNull(message);
        Assert.Equal("1", message!.GetId());
    }

    [Fact]
    public void TryDeserialize_InvalidJson_ReturnsFalseWithoutThrowing()
    {
        var success = RetryMessageHelper.TryDeserialize(
            _serializer,
            "{\"Headers\":{\"cap-msg-id\":",
            out var message,
            out var error);

        Assert.False(success);
        Assert.Null(message);
        Assert.NotNull(error);
    }

    [Fact]
    public void TryDeserialize_EmptyContent_ReturnsFalse()
    {
        var success = RetryMessageHelper.TryDeserialize(_serializer, "", out var message, out var error);

        Assert.False(success);
        Assert.Null(message);
        Assert.NotNull(error);
    }

    private static Message CreateMessage(string id)
    {
        return new Message(
            new Dictionary<string, string>
            {
                [Headers.MessageId] = id,
                [Headers.MessageName] = "test.topic"
            },
            "payload");
    }
}
