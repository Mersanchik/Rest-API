using System.Text;
using System.Text.Json;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace FirstApi.Services
{
    public class RabbitMqProducer
    {
        private readonly string _hostname = "localhost";
        private readonly string _queueName = "task_queue";

        private IConnection? _connection; // Соединение с RabbitMQ (открывается 1 раз)
        private IChannel? _channel; // Канал — через него публикуем сообщения

        public RabbitMqProducer()
        {
            // При создании сервиса сразу пытаемся подключиться
            InitializeAsync().GetAwaiter().GetResult();
        }

        /// <summary>
        /// Создание соединения и канала
        /// </summary>
        private async Task InitializeAsync()
        {
            try
            {
                var factory = new ConnectionFactory()
                {
                    HostName = _hostname
                };

                // создаём соединение асинхронно
                _connection = await factory.CreateConnectionAsync();

                _channel = await _connection.CreateChannelAsync();

                // QueueDeclare асинхронный
                await _channel.QueueDeclareAsync(
                    queue: _queueName,
                    durable: true,
                    exclusive: false,
                    autoDelete: false,
                    arguments: null
                );

                Console.WriteLine("[RabbitMQ] Connected and ready.");
            }
            catch (BrokerUnreachableException ex)
            {
                Console.WriteLine("RabbitMQ unreachable: " + ex.Message);
            }
            catch (Exception ex)
            {
                Console.WriteLine("RabbitMQ connection failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Публикация сообщений в очередь
        /// </summary>
        public async Task SendMessageAsync(object message)
        {
            // Проверяем соединение
            if (_connection == null || _channel == null)
            {
                Console.WriteLine("RabbitMQ NOT READY — reconnecting...");
                await InitializeAsync();

                if (_connection == null || _channel == null)
                {
                    Console.WriteLine("RabbitMQ is STILL NOT available.");
                    return;
                }
            }

            // сериализуем объект в JSON
            string json = JsonSerializer.Serialize(message);
            byte[] body = Encoding.UTF8.GetBytes(json);

            // тело сообщения как ReadOnlyMemory<byte>
            ReadOnlyMemory<byte> memoryBody = body;

            await _channel.BasicPublishAsync(
                exchange: "",
                routingKey: _queueName,
                body: memoryBody,
                cancellationToken: CancellationToken.None
            );

            Console.WriteLine($"[RabbitMQ] Sent: {json}");
        }

        /// <summary>
        /// Закрытие соединения
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            if (_channel != null)
                await _channel.CloseAsync();

            if (_connection != null)
                await _connection.CloseAsync();
        }
    }
}