// Copyright (c) .NET Core Community. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System;
using DotNetCore.CAP.Messages;
using DotNetCore.CAP.Serialization;
using Microsoft.Extensions.Logging;

namespace DotNetCore.CAP.Persistence;

/// <summary>
/// Helpers for reading stored messages during a retry pass.
/// </summary>
public static class RetryMessageHelper
{
    public static bool TryDeserialize(
        ISerializer serializer,
        string? content,
        out Message? message,
        out Exception? error)
    {
        message = null;
        error = null;

        try
        {
            if (string.IsNullOrEmpty(content))
            {
                error = new InvalidOperationException("Message content is empty.");
                return false;
            }

            message = serializer.Deserialize(content);
            if (message == null)
            {
                error = new InvalidOperationException("Deserializer returned null.");
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex;
            return false;
        }
    }

    public static void LogUnreadableRetryMessage(ILogger logger, string messageId, Exception error)
    {
        logger.LogError(
            error,
            "Failed to deserialize retry message {MessageId}. The message is marked as Failed and will not be retried. Content is kept for inspection.",
            messageId);
    }

    public static void LogSetAsideFailure(ILogger logger, string messageId, Exception error)
    {
        logger.LogError(
            error,
            "Failed to mark unreadable retry message {MessageId} as Failed.",
            messageId);
    }
}
