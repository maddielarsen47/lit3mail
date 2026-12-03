using Microsoft.Data.Sqlite;

namespace Lit3Mail;

internal sealed partial class LocalDatabase
{
    public string LoadTrustedAuthServices(Guid account, string key)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT trusted_authserv FROM protocol_settings WHERE account_id=$account AND connection_key=$key";
        command.Parameters.AddWithValue("$account", account.ToString()); command.Parameters.AddWithValue("$key", key);
        return command.ExecuteScalar() as string ?? "";
    }

    public void SaveTrustedAuthServices(Guid account, string key, string services)
    {
        using var connection = Open(); using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO protocol_settings VALUES ($account,$key,$services) ON CONFLICT(account_id,connection_key) DO UPDATE SET trusted_authserv=excluded.trusted_authserv";
        command.Parameters.AddWithValue("$account", account.ToString()); command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$services", services); command.ExecuteNonQuery();
    }

    public string? ProtocolActionState(Guid account, string key, string message, string action)
    {
        using var connection = Open(); using var command = connection.CreateCommand();
        command.CommandText = "SELECT state FROM protocol_actions WHERE account_id=$account AND connection_key=$key AND message_id=$message AND action=$action";
        ActionParameters(command, account, key, message, action); return command.ExecuteScalar() as string;
    }

    public bool ClaimProtocolAction(Guid account, string key, string message, string action)
    {
        using var connection = Open(); using var command = connection.CreateCommand();
        command.CommandText = "INSERT OR IGNORE INTO protocol_actions VALUES ($account,$key,$message,$action,'pending')";
        ActionParameters(command, account, key, message, action); return command.ExecuteNonQuery() == 1;
    }

    public void FinishProtocolAction(Guid account, string key, string message, string action, string? state)
    {
        using var connection = Open(); using var command = connection.CreateCommand();
        command.CommandText = state is null
            ? "DELETE FROM protocol_actions WHERE account_id=$account AND connection_key=$key AND message_id=$message AND action=$action"
            : "UPDATE protocol_actions SET state=$state WHERE account_id=$account AND connection_key=$key AND message_id=$message AND action=$action";
        ActionParameters(command, account, key, message, action);
        if (state is not null) command.Parameters.AddWithValue("$state", state);
        command.ExecuteNonQuery();
    }

    private static void ActionParameters(SqliteCommand command, Guid account, string key, string message, string action)
    {
        command.Parameters.AddWithValue("$account", account.ToString()); command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$message", message); command.Parameters.AddWithValue("$action", action);
    }
}
