var completed = userSession.getNote("authenticators-completed");
var verified = false;
if (completed) {
  var executions = JSON.parse(completed);
  for (var id in executions) {
    var execution = realm.getAuthenticationExecutionById(id);
    if (execution && execution.getAuthenticator() === "auth-otp-form") {
      verified = true;
    }
  }
}
verified ? true : null;
