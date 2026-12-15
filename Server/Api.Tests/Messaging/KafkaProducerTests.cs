// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using Confluent.Kafka;
using Gaeco.Guideline.Api.Messaging;
using Gaeco.Guideline.Api.Options;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Gaeco.Guideline.Api.Tests.Messaging;

/// <summary>How the producer handles the errors of a commit and an abort, on a substitute Kafka client.</summary>
public class KafkaProducerTests
{
    private readonly List<IProducer<string, byte[]?>> _clients = [];
    private readonly Queue<Exception> _commitErrors = new();
    private readonly KafkaProducer _producer;

    public KafkaProducerTests()
    {
        _producer = new KafkaProducer(
            Microsoft.Extensions.Options.Options.Create(new KafkaOptions { Address = "broker:9092" }),
            Microsoft.Extensions.Options.Options.Create(new KeycloakOptions()),
            NullLogger<KafkaProducer>.Instance,
            _ =>
            {
                var client = Substitute.For<IProducer<string, byte[]?>>();
                client.When(c => c.CommitTransaction(Arg.Any<TimeSpan>())).Do(_ =>
                {
                    if (_commitErrors.TryDequeue(out var error))
                        throw error;
                });
                _clients.Add(client);
                return client;
            });
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IProducer<string, byte[]?> Client => _clients[^1];

    [Fact]
    public async Task Commit_RetriableError_CommitsTheSameTransactionAgain()
    {
        await _producer.BeginTransactionAsync(Ct);
        _commitErrors.Enqueue(new KafkaRetriableException(new Error(ErrorCode.Local_TimedOut, "timed out")));
        _commitErrors.Enqueue(new KafkaRetriableException(new Error(ErrorCode.NotCoordinatorForGroup, "coordinator moved")));

        await _producer.CommitTransactionAsync(Ct);

        Client.Received(3).CommitTransaction(Arg.Any<TimeSpan>());
        Client.DidNotReceive().AbortTransaction(Arg.Any<TimeSpan>());
        Client.Received(1).BeginTransaction();
        // The transaction is committed: the next one begins on the same client.
        await _producer.BeginTransactionAsync(Ct);
        Assert.Single(_clients);
    }

    [Fact]
    public async Task Commit_RetriableErrorEveryTime_ReplacesTheClientAndTheOutcomeIsUnknown()
    {
        await _producer.BeginTransactionAsync(Ct);
        for (var i = 0; i < KafkaProducer.MaxCommitAttempts; i++)
            _commitErrors.Enqueue(new KafkaRetriableException(new Error(ErrorCode.Local_TimedOut, "timed out")));

        await Assert.ThrowsAsync<TransactionOutcomeUnknownException>(() => _producer.CommitTransactionAsync(Ct));

        Client.Received(KafkaProducer.MaxCommitAttempts).CommitTransaction(Arg.Any<TimeSpan>());
        await AssertReplacedAsync();
    }

    [Fact]
    public async Task Commit_RequiresAbort_LeavesTheTransactionOpenForTheAbort()
    {
        await _producer.BeginTransactionAsync(Ct);
        _commitErrors.Enqueue(new KafkaTxnRequiresAbortException(new Error(ErrorCode.InvalidProducerEpoch, "timed out")));

        await Assert.ThrowsAsync<KafkaTxnRequiresAbortException>(() => _producer.CommitTransactionAsync(Ct));
        await _producer.AbortTransactionAsync();

        Client.Received(1).CommitTransaction(Arg.Any<TimeSpan>());
        Client.Received(1).AbortTransaction(Arg.Any<TimeSpan>());
        // A new transaction on the same client.
        await _producer.BeginTransactionAsync(Ct);
        Assert.Single(_clients);
        Client.DidNotReceive().Dispose();
    }

    [Fact]
    public async Task Commit_FatalError_ReplacesTheClientAndTheOutcomeIsUnknown()
    {
        await _producer.BeginTransactionAsync(Ct);
        _commitErrors.Enqueue(new KafkaException(new Error(ErrorCode.Local_Fatal, "fenced", isFatal: true)));

        var ex = await Assert.ThrowsAsync<TransactionOutcomeUnknownException>(() => _producer.CommitTransactionAsync(Ct));

        Assert.True(Assert.IsType<KafkaException>(ex.InnerException).Error.IsFatal);
        Client.Received(1).CommitTransaction(Arg.Any<TimeSpan>());
        // Nothing left to abort.
        await _producer.AbortTransactionAsync();
        Client.DidNotReceive().AbortTransaction(Arg.Any<TimeSpan>());
        await AssertReplacedAsync();
    }

    [Fact]
    public async Task Abort_Fails_ReplacesTheClientAndTheOutcomeIsUnknown()
    {
        await _producer.BeginTransactionAsync(Ct);
        Client.When(c => c.AbortTransaction(Arg.Any<TimeSpan>()))
            .Do(_ => throw new KafkaException(new Error(ErrorCode.Local_TimedOut, "timed out")));

        await Assert.ThrowsAsync<TransactionOutcomeUnknownException>(_producer.AbortTransactionAsync);

        await AssertReplacedAsync();
    }

    /// <summary>The client was disposed; the next transaction creates a new one and initializes it.</summary>
    private async Task AssertReplacedAsync()
    {
        var failed = Client;
        failed.Received(1).Dispose();

        await _producer.BeginTransactionAsync(Ct);

        Assert.Equal(2, _clients.Count);
        Assert.NotSame(failed, Client);
        Client.Received(1).InitTransactions(Arg.Any<TimeSpan>());
        Client.Received(1).BeginTransaction();
    }
}
