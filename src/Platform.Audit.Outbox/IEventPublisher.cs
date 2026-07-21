using RabbitMQ.Client;
using System.Text;

namespace Platform.Audit.Outbox;

public interface IEventPublisher
{
    /// <summary>Publishes durably and blocks until the broker confirms, or throws.</summary>
    void PublishConfirmed(string payloadJson, Guid messageId);
}

public sealed record RabbitMqOptions
{
    public string HostName { get; init; } = "localhost";
    public string Exchange { get; init; } = "audit";
    public string RoutingKey { get; init; } = "audit.event";
    public string UserName { get; init; } = "guest";
    public string Password { get; init; } = "guest";
}

/// <summary>
/// RabbitMQ.Client 6.x. Durable exchange + persistent messages + publisher
/// confirms — the three things that stop audit events being silently dropped.
/// The broker connection/channel is reused across publishes.
/// </summary>
public sealed class RabbitMqEventPublisher : IEventPublisher, IDisposable
{
    private readonly RabbitMqOptions _opt;
    private readonly IConnection _connection;
    private readonly IModel _channel;
    private readonly object _gate = new();

    public RabbitMqEventPublisher(RabbitMqOptions opt)
    {
        _opt = opt;
        var factory = new ConnectionFactory
        {
            HostName = opt.HostName,
            UserName = opt.UserName,
            Password = opt.Password,
            AutomaticRecoveryEnabled = true,
        };
        _connection = ConnectWithRetry(factory);
        _channel = _connection.CreateModel();
        _channel.ExchangeDeclare(opt.Exchange, ExchangeType.Direct, durable: true, autoDelete: false);
        _channel.ConfirmSelect(); // enable publisher confirms on this channel
    }

    public void PublishConfirmed(string payloadJson, Guid messageId)
    {
        var body = Encoding.UTF8.GetBytes(payloadJson);
        // IModel is not thread-safe; serialize access.
        lock (_gate)
        {
            var props = _channel.CreateBasicProperties();
            props.Persistent = true;                    // survive broker restart
            props.MessageId = messageId.ToString();
            props.ContentType = "application/json";

            _channel.BasicPublish(_opt.Exchange, _opt.RoutingKey, mandatory: true, props, body);
            _channel.WaitForConfirmsOrDie(TimeSpan.FromSeconds(10)); // throws if not acked
        }
    }

    private static IConnection ConnectWithRetry(ConnectionFactory factory)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return factory.CreateConnection("audit-outbox-relay");
            }
            catch when (attempt < 15)
            {
                Thread.Sleep(TimeSpan.FromSeconds(2));
            }
        }
    }

    public void Dispose()
    {
        _channel.Dispose();
        _connection.Dispose();
    }
}
