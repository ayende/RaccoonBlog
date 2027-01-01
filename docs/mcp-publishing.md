# Publishing through MCP

`https://www.ayende.com/blog/mcp` is an MCP server. It lets Claude, or any other MCP client, schedule posts. The skill in `skills/publish-blog-post` tells Claude how to use it.

## Setup

1. In the Google Cloud console, create an OAuth client of type "Web application". Add the redirect URI `https://www.ayende.com/blog/signin-google`.
2. Set `Google__ClientId` and `Google__ClientSecret` for the application.
3. Make sure that `AppSettings:MainUrl` is the public URL, `https://www.ayende.com/blog`. The OAuth metadata, the Google callback and the links in the emails use it. Any other host name, `ayende.com` included, does not work for the connector.
4. The email of the blog user must be the same as the email of the Google account. Sign-in never creates a user.
5. In Claude, add a custom connector with the URL `https://www.ayende.com/blog/mcp`.
6. Zip the `skills/publish-blog-post` folder, and upload it to Claude as a skill.

nginx accepts request bodies of 1 MB by default. Set `client_max_body_size 10m` to upload larger images.

## How it works

- The application is its own OAuth 2.1 authorization server. Any client can register, but each one needs the approval of a user who signed in with Google. A password session is not enough.
- Access tokens work for one hour, and only on `/mcp`. Refresh tokens work once, for up to 90 days.
- To disconnect a client, delete its `OAuthTickets` documents. To stop all access of a user, disable the user.
- The tools only change posts that are not published yet. Each new post sends an email to the blog owner.
