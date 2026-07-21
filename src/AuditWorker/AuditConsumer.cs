using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Platform.Audit.Contracts;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Platform.AuditWorker;

/// <summary>
/// Consumes audit events and appends them to the tamper-evident store. Uses
/// manual ack: a message is only removed from the queue once it is durably
/// persisted. Dedupes on EventId so the relay's at-least-once delivery is safe.
/// </summary>
public sealed record AuditConsumerOptions
{
    public string HostName { get; init; } = "localhost";
    public string UserName { get; init; } = "guest";
    public string Password { get; init; } = "guest";
}

public sealed class AuditConsumer : BackgroundService
{
    private readonly IAuditStore _store;
    private readonly AuditConsumerOptions _opt;
    private readonly ILogger<AuditConsumer> _logger;
    private IConnection? _connection;
    private IModel? _channel;

    private const string Exchange = "audit";
    private const string Queue = "audit.persist";
    private const string RoutingKey = "audit.event";

    public AuditConsumer(IAuditStore store, AuditConsumerOptions opt, ILogger<AuditConsumer> logger)
    {
        _store = store;
        _opt = opt;
        _logger = logger;
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var factory = new ConnectionFactory
        {
            HostName = _opt.HostName,
            UserName = _opt.UserName,
            Password = _opt.Password,
            AutomaticRecoveryEnabled = true,
        };
        _connection = ConnectWithRetry(factory, stoppingToken);
        _channel = _connection.CreateModel();

        _channel.ExchangeDeclare(Exchange, ExchangeType.Direct, durable: true, autoDelete: false);
        _channel.QueueDeclare(Queue, durable: true, exclusive: false, autoDelete: false);
        _channel.QueueBind(Queue, Exchange, RoutingKey);
        _channel.BasicQos(0, prefetchCount: 20, global: false);

        var consumer = new EventingBasicConsumer(_channel);
        consumer.Received += OnReceived;
        _channel.BasicConsume(Queue, autoAck: false, consumer);

        return Task.CompletedTask;
    }

    private void OnReceived(object? sender, BasicDeliverEventArgs ea)
    {
        try
        {
            var json = Encoding.UTF8.GetString(ea.Body.ToArray());
            var evt = JsonSerializer.Deserialize<AuditEvent>(json, JsonOpts)
                      ?? throw new InvalidOperationException("Empty audit event.");

            _store.Append(evt);              // idempotent on EventId, hash-chained
            _channel!.BasicAck(ea.DeliveryTag, multiple: false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to persist audit event; requeueing.");
            // requeue once; a poison-message policy / DLX should bound retries.
            _channel!.BasicNack(ea.DeliveryTag, multiple: false, requeue: true);
        }
    }

    private IConnection ConnectWithRetry(ConnectionFactory factory, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return factory.CreateConnection("audit-worker");
            }
            catch (Exception ex) when (attempt < 15 && !ct.IsCancellationRequested)
            {
                _logger.LogWarning("Broker not ready (attempt {Attempt}): {Message}", attempt, ex.Message);
                Task.Delay(TimeSpan.FromSeconds(2), ct).GetAwaiter().GetResult();
            }
        }
    }

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    public override void Dispose()
    {
        _channel?.Dispose();
        _connection?.Dispose();
        base.Dispose();
    }
}
